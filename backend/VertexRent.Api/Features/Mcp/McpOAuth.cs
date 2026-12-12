using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace VertexRent.Api;

/// <summary>
/// OAuth 2.1 mínimo para el MCP (lo que exigen Gemini, ChatGPT y Claude.ai): descubrimiento, registro dinámico de clientes,
/// código de autorización con PKCE (S256) y refresh token. SIN ESTADO: cliente, código y tokens son JWT firmados, así que no hay
/// tablas nuevas, y todo deja de valer al cambiar la contraseña (token_version) o desactivar la cuenta.
/// La persona inicia sesión con su correo y contraseña de la app en una página propia; el asistente nunca ve la contraseña.
/// </summary>
public static class McpOAuth
{
    const string AccesoExpira = "1h";
    const int AccesoSegundos = 3600;
    const string RefrescoExpira = "30d";
    const long MaxSesionSegundos = 90L * 86400; // tope absoluto desde el inicio de sesión: el refresh no la extiende para siempre
    static readonly string[] Identidad = ["id", "email", "rol", "nombre_completo", "tv", "admin_id", "permisos"];
    // Códigos de autorización ya canjeados (un solo uso). Basta en memoria: viven 60 s.
    static readonly ConcurrentDictionary<string, DateTime> Usados = new();

    public static string Emisor(HttpContext c) => $"{c.Request.Scheme}://{c.Request.Host}";

    public static void Map(WebApplication app)
    {
        IResult Recurso(HttpContext c) => Api.Json(new Dictionary<string, object?>
        {
            ["resource"] = Emisor(c) + "/mcp", ["authorization_servers"] = new[] { Emisor(c) },
            ["bearer_methods_supported"] = new[] { "header" }, ["scopes_supported"] = new[] { "mcp" },
        });
        app.MapGet("/.well-known/oauth-protected-resource", (HttpContext c) => Recurso(c));
        app.MapGet("/.well-known/oauth-protected-resource/mcp", (HttpContext c) => Recurso(c));

        IResult Servidor(HttpContext c) => Api.Json(new Dictionary<string, object?>
        {
            ["issuer"] = Emisor(c),
            ["authorization_endpoint"] = Emisor(c) + "/oauth/authorize",
            ["token_endpoint"] = Emisor(c) + "/oauth/token",
            ["registration_endpoint"] = Emisor(c) + "/oauth/register",
            ["response_types_supported"] = new[] { "code" },
            ["grant_types_supported"] = new[] { "authorization_code", "refresh_token" },
            ["code_challenge_methods_supported"] = new[] { "S256" },
            ["token_endpoint_auth_methods_supported"] = new[] { "none" },
            ["scopes_supported"] = new[] { "mcp" },
        });
        app.MapGet("/.well-known/oauth-authorization-server", (HttpContext c) => Servidor(c));
        app.MapGet("/.well-known/oauth-authorization-server/mcp", (HttpContext c) => Servidor(c));

        app.MapPost("/oauth/register", H(Registrar)).Limit(RateLimits.Token, "oauth-reg");
        app.MapGet("/oauth/authorize", H(c => Task.FromResult(Formulario(c, Parametros(c.Request.Query.ToDictionary(k => k.Key, k => k.Value.ToString())), null))));
        app.MapPost("/oauth/authorize", H(Autorizar)).Limit(RateLimits.Auth, "auth");
        app.MapPost("/oauth/token", H(Token)).Limit(RateLimits.Token, "oauth-token");
    }

    // ── Registro dinámico de clientes (RFC 7591): el client_id es un JWT firmado con sus redirect_uris ──
    static async Task<IResult> Registrar(HttpContext c)
    {
        var b = await Api.Body(c);
        var uris = (b["redirect_uris"] as JsonArray)?.Select(x => Js.Str(x) ?? "").ToList() ?? [];
        if (uris.Count is 0 or > 10 || uris.Any(u => !RedirectValido(u)))
        {
            // Diagnóstico: son URLs públicas del cliente, no secretos.
            Console.Error.WriteLine($"oauth/register rechazado: ct={c.Request.ContentType} uris=[{string.Join(" | ", uris)}] claves=[{string.Join(",", b.Select(k => k.Key))}]");
            return Api.Json(new { error = "invalid_redirect_uri", error_description = "redirect_uris debe usar https (o http en localhost), sin fragmento." }, 400);
        }
        // Autodeclarado: se quitan caracteres de control, de dirección (bidi) y lo que parezca un enlace.
        var nombre = new string((Js.Str(b["client_name"]) ?? "").Where(ch => !char.IsControl(ch) && ch is not ('\u200E' or '\u200F' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069')) && ch is not ('<' or '>' or '/' or ':')).ToArray()).Trim();
        if (nombre.Length == 0) nombre = "Asistente de IA";
        if (nombre.Length > 80) nombre = nombre[..80];
        var id = Jwt.Create(new JsonObject { ["scope"] = "oauth_client", ["name"] = nombre, ["uris"] = new JsonArray(uris.Select(u => (JsonNode)u).ToArray()) }, "365d");
        return Api.Json(new Dictionary<string, object?>
        {
            ["client_id"] = id, ["client_name"] = nombre, ["redirect_uris"] = uris,
            ["token_endpoint_auth_method"] = "none", ["grant_types"] = new[] { "authorization_code", "refresh_token" }, ["response_types"] = new[] { "code" },
        }, 201);
    }

    static bool RedirectValido(string u)
    {
        if (u.Length > 500 || !Uri.TryCreate(u, UriKind.Absolute, out var uri) || !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.UserInfo)) return false;
        return uri.Scheme == "https" || (uri.Scheme == "http" && (uri.IsLoopback || uri.Host == "localhost"));
    }

    // ── Autorización: página de inicio de sesión propia ──
    // Asistentes conocidos: el resto se acepta pero con advertencia visible.
    // NO van los redireccionadores compartidos (p. ej. oauth-redirect.googleusercontent.com): cualquiera puede crear un conector que use esa misma dirección.
    static readonly string[] Conocidos = ["claude.ai", "claude.com", "anthropic.com", "chatgpt.com", "openai.com", "gemini.google.com"];

    sealed record Peticion(string ClientId, string RedirectUri, string Challenge, string? State, string? Error);

    static Peticion Parametros(IDictionary<string, string> q)
    {
        string G(string k) => q.TryGetValue(k, out var v) ? v : "";
        var err = G("response_type") != "code" ? "response_type debe ser 'code'"
            : G("code_challenge_method") != "S256" || G("code_challenge").Length is < 43 or > 128 ? "Se requiere PKCE (S256)"
            : null;
        return new(G("client_id"), G("redirect_uri"), G("code_challenge"), G("state") is { Length: > 0 and <= 500 } s ? s : null, err);
    }

    static JsonObject? Cliente(Peticion p)
    {
        var j = Jwt.Verify(p.ClientId);
        if (j == null || Js.Str(j["scope"]) != "oauth_client") return null;
        return (j["uris"] as JsonArray)?.Any(u => Js.Str(u) == p.RedirectUri) == true ? j : null;
    }

    static IResult Formulario(HttpContext c, Peticion p, string? error)
    {
        var cli = Cliente(p);
        if (cli == null || p.Error != null)
            Console.Error.WriteLine($"oauth/authorize rechazado: motivo={(p.Error ?? (Jwt.Verify(p.ClientId) == null ? "client_id no es de este servidor" : "redirect_uri no coincide"))} redirect_uri={p.RedirectUri}");
        if (cli == null || p.Error != null) return Pagina("No se puede continuar", $"<p class='err'>{E(p.Error ?? "Solicitud de conexión inválida o expirada. Vuelve a intentarlo desde el asistente.")}</p>", 400);
        var host = new Uri(p.RedirectUri).IdnHost;   // punycode: un dominio con letras parecidas se ve como xn--…
        var conocido = Conocidos.Any(d => host == d || host.EndsWith("." + d));
        var aviso = conocido ? "" : $"<p class='err'>Aplicación no verificada. Continúa solo si tú acabas de iniciar esta conexión desde un asistente de IA que reconoces; tus datos se enviarán a <b>{E(host)}</b>.</p>";
        var h = $@"<p>Se enviarán tus datos de NethRent a <b>{E(host)}</b>.</p>
<p class='m'>La aplicación se identifica como «{E(Js.Str(cli["name"]) ?? "Asistente")}» (dato que ella misma declara, no verificado).</p>{aviso}
<p>Podrá <b>consultar</b> tus datos.</p>
<p class='m'>Solo lectura: no puede modificar nada y ve únicamente lo que tu cuenta puede ver.</p>
{(error != null ? $"<p class='err'>{E(error)}</p>" : "")}
<form method='post' action='/oauth/authorize'>
<input type='hidden' name='response_type' value='code'><input type='hidden' name='code_challenge_method' value='S256'>
<input type='hidden' name='client_id' value='{E(p.ClientId)}'><input type='hidden' name='redirect_uri' value='{E(p.RedirectUri)}'>
<input type='hidden' name='code_challenge' value='{E(p.Challenge)}'><input type='hidden' name='state' value='{E(p.State ?? "")}'>
<label>Correo<input name='email' type='email' autocomplete='username' required autofocus></label>
<label>Contraseña<input name='password' type='password' autocomplete='current-password' required></label>
<button type='submit'>Iniciar sesión y permitir</button></form>";
        return Pagina("Conectar con NethRent", h, error != null ? 401 : 200);
    }

    static async Task<IResult> Autorizar(HttpContext c)
    {
        var f = await c.Request.ReadFormAsync();
        var p = Parametros(f.ToDictionary(k => k.Key, k => k.Value.ToString()));
        if (Cliente(p) == null || p.Error != null) return Formulario(c, p, null);
        var email = f["email"].ToString(); var pass = f["password"].ToString();
        Dictionary<string, object?> login;
        try { login = await AuthService.Login(email, pass); }
        catch (AppError e) when (e.StatusCode == 401) { return Formulario(c, p, "Correo o contraseña incorrectos."); }

        var sesion = Jwt.Verify(login["token"] as string)!;
        var codigo = Firmar(sesion, "oauth_code", "60s", ("cid", p.ClientId), ("ru", p.RedirectUri), ("cc", p.Challenge),
            ("jti", Convert.ToHexString(RandomNumberGenerator.GetBytes(16))), ("at", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString()));
        var url = p.RedirectUri + (p.RedirectUri.Contains('?') ? "&" : "?") + "code=" + Uri.EscapeDataString(codigo)
            + (p.State != null ? "&state=" + Uri.EscapeDataString(p.State) : "");
        return Results.Redirect(url);
    }

    // ── Token: canje del código (PKCE) y refresh ──
    static async Task<IResult> Token(HttpContext c)
    {
        c.Response.Headers.CacheControl = "no-store";
        var b = await Api.Body(c);
        string G(string k) => Js.Str(b[k]) ?? "";
        static IResult Err(string e, string d, int s = 400) => Api.Json(new { error = e, error_description = d }, s);

        JsonObject? origen;
        switch (G("grant_type"))
        {
            case "authorization_code":
                origen = Jwt.Verify(G("code"));
                if (origen == null || Js.Str(origen["scope"]) != "oauth_code" || Js.Str(origen["cid"]) != G("client_id") || Js.Str(origen["ru"]) != G("redirect_uri"))
                    return Err("invalid_grant", "Código inválido o expirado.");
                var verifier = G("code_verifier");
                var esperado = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                if (verifier.Length is < 43 or > 128 || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(esperado), Encoding.ASCII.GetBytes(Js.Str(origen["cc"]) ?? "")))
                    return Err("invalid_grant", "PKCE inválido.");
                // Se identifica por un valor DENTRO del payload firmado (jti), no por la firma: así no hay re-codificaciones equivalentes.
                var jti = Js.Str(origen["jti"]);
                if (string.IsNullOrEmpty(jti)) return Err("invalid_grant", "Código inválido.");
                if (Usados.Count > 1000) foreach (var k in Usados.Where(k => k.Value < DateTime.UtcNow).Select(k => k.Key).ToList()) Usados.TryRemove(k, out _);
                if (!Usados.TryAdd(jti, DateTime.UtcNow.AddMinutes(2))) return Err("invalid_grant", "El código ya se usó.");
                break;
            case "refresh_token":
                origen = Jwt.Verify(G("refresh_token"));
                if (origen == null || Js.Str(origen["scope"]) != "mcp_refresh" || Js.Str(origen["cid"]) != G("client_id"))
                    return Err("invalid_grant", "Refresh token inválido o expirado.");
                break;
            default: return Err("unsupported_grant_type", "grant_type no soportado.");
        }
        if (!long.TryParse(Js.Str(origen["at"]), out var inicio) || DateTimeOffset.UtcNow.ToUnixTimeSeconds() - inicio > MaxSesionSegundos)
            return Err("invalid_grant", "La autorización venció; vuelve a conectar.");
        try { await Guards.SesionVigente(Js.Str(origen["id"]) ?? "", origen); }
        catch (AppError) { return Err("invalid_grant", "La sesión ya no es válida."); }

        var cid = G("client_id");
        return Api.Json(new Dictionary<string, object?>
        {
            ["access_token"] = Firmar(origen, "mcp", AccesoExpira, ("at", Js.Str(origen["at"]) ?? "")), ["token_type"] = "Bearer", ["expires_in"] = AccesoSegundos,
            ["refresh_token"] = Firmar(origen, "mcp_refresh", RefrescoExpira, ("cid", cid), ("at", Js.Str(origen["at"]) ?? "")), ["scope"] = "mcp",
        });
    }

    static string Firmar(JsonObject origen, string scope, string expira, params (string, string)[] extra)
    {
        var p = new JsonObject();
        foreach (var k in Identidad) if (origen[k] is { } v) p[k] = v.DeepClone();
        p["scope"] = scope;
        foreach (var (k, v) in extra) p[k] = v;
        return Jwt.Create(p, expira);
    }

    static string E(string s) => WebUtility.HtmlEncode(s);

    static IResult Pagina(string titulo, string cuerpo, int status)
    {
        var html = $@"<!doctype html><html lang='es'><head><meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'>
<title>{E(titulo)} | NethRent</title><style>
body{{font:16px system-ui,sans-serif;background:#0b1220;color:#e5e7eb;display:grid;place-items:center;min-height:100vh;margin:0;padding:16px}}
main{{background:#111a2e;border:1px solid #243049;border-radius:16px;padding:28px;max-width:420px;width:100%}}
h1{{font-size:20px;margin:0 0 14px}}label{{display:block;margin:14px 0 0;font-size:14px}}
input{{display:block;width:100%;box-sizing:border-box;margin-top:6px;padding:11px;border-radius:10px;border:1px solid #324066;background:#0b1220;color:inherit;font-size:16px}}
button{{margin-top:20px;width:100%;padding:12px;border:0;border-radius:10px;background:#3b82f6;color:#fff;font-weight:700;font-size:16px;cursor:pointer}}
.m{{color:#9ca3af;font-size:14px}}.err{{background:#3b1219;color:#fca5a5;padding:10px 12px;border-radius:10px;font-size:14px}}
</style></head><body><main><h1>{E(titulo)}</h1>{cuerpo}</main></body></html>";
        return new HtmlSeguro(html, status);
    }

    /// <summary>HTML con cabeceras que impiden incrustar la página de acceso en otro sitio (clickjacking).</summary>
    sealed class HtmlSeguro(string html, int status) : IResult, Microsoft.AspNetCore.Http.IStatusCodeHttpResult
    {
        // Declararlo es lo que hace que el limitador de intentos cuente un acceso fallido (401/400).
        public int? StatusCode => status;
        public async Task ExecuteAsync(HttpContext c)
        {
            c.Response.StatusCode = status;
            c.Response.ContentType = "text/html; charset=utf-8";
            c.Response.Headers["Cache-Control"] = "no-store";
            c.Response.Headers["X-Frame-Options"] = "DENY";
            c.Response.Headers["Content-Security-Policy"] = "frame-ancestors 'none'; base-uri 'none'; object-src 'none'";
            await c.Response.WriteAsync(html);
        }
    }
}
