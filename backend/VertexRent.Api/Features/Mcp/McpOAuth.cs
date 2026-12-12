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
    const string RefrescoExpira = "90d";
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
        if (uris.Count is 0 or > 5 || uris.Any(u => !RedirectValido(u)))
            return Api.Json(new { error = "invalid_redirect_uri", error_description = "redirect_uris debe usar https (o http en localhost), sin fragmento." }, 400);
        var nombre = (Js.Str(b["client_name"]) ?? "Asistente de IA").Trim();
        if (nombre.Length is 0 or > 80) nombre = nombre.Length == 0 ? "Asistente de IA" : nombre[..80];
        var id = Jwt.Create(new JsonObject { ["scope"] = "oauth_client", ["name"] = nombre, ["uris"] = new JsonArray(uris.Select(u => (JsonNode)u).ToArray()) }, "3650d");
        return Api.Json(new Dictionary<string, object?>
        {
            ["client_id"] = id, ["client_name"] = nombre, ["redirect_uris"] = uris,
            ["token_endpoint_auth_method"] = "none", ["grant_types"] = new[] { "authorization_code", "refresh_token" }, ["response_types"] = new[] { "code" },
        }, 201);
    }

    static bool RedirectValido(string u)
    {
        if (u.Length > 500 || !Uri.TryCreate(u, UriKind.Absolute, out var uri) || !string.IsNullOrEmpty(uri.Fragment)) return false;
        return uri.Scheme == "https" || (uri.Scheme == "http" && (uri.IsLoopback || uri.Host == "localhost"));
    }

    // ── Autorización: página de inicio de sesión propia ──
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
        if (cli == null || p.Error != null) return Pagina("No se puede continuar", $"<p class='err'>{E(p.Error ?? "Solicitud de conexión inválida o expirada. Vuelve a intentarlo desde el asistente.")}</p>", 400);
        var host = new Uri(p.RedirectUri).Host;
        var h = $@"<p><b>{E(Js.Str(cli["name"]) ?? "Un asistente")}</b> (<span class='m'>{E(host)}</span>) quiere <b>consultar</b> tus datos de NethRent.</p>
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
        var codigo = Firmar(sesion, "oauth_code", "60s", ("cid", p.ClientId), ("ru", p.RedirectUri), ("cc", p.Challenge));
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
                var firma = G("code")[(G("code").LastIndexOf('.') + 1)..];
                if (Usados.Count > 1000) foreach (var k in Usados.Where(k => k.Value < DateTime.UtcNow).Select(k => k.Key).ToList()) Usados.TryRemove(k, out _);
                if (!Usados.TryAdd(firma, DateTime.UtcNow.AddMinutes(2))) return Err("invalid_grant", "El código ya se usó.");
                break;
            case "refresh_token":
                origen = Jwt.Verify(G("refresh_token"));
                if (origen == null || Js.Str(origen["scope"]) != "mcp_refresh" || Js.Str(origen["cid"]) != G("client_id"))
                    return Err("invalid_grant", "Refresh token inválido o expirado.");
                break;
            default: return Err("unsupported_grant_type", "grant_type no soportado.");
        }
        try { await Guards.SesionVigente(Js.Str(origen["id"]) ?? "", origen); }
        catch (AppError) { return Err("invalid_grant", "La sesión ya no es válida."); }

        var cid = G("client_id");
        return Api.Json(new Dictionary<string, object?>
        {
            ["access_token"] = Firmar(origen, "mcp", AccesoExpira), ["token_type"] = "Bearer", ["expires_in"] = AccesoSegundos,
            ["refresh_token"] = Firmar(origen, "mcp_refresh", RefrescoExpira, ("cid", cid)), ["scope"] = "mcp",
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
