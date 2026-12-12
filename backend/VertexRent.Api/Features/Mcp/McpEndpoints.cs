using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace VertexRent.Api;

/// <summary>Cliente HTTP hacia la propia API (por defecto loopback). Las pruebas lo reemplazan por el del servidor en memoria.</summary>
public delegate HttpClient McpHttp();

/// <summary>
/// Servidor MCP (Streamable HTTP, sin estado, JSON-RPC 2.0) de SOLO LECTURA para preguntarle a Claude, ChatGPT o Gemini.
/// Cada persona entra con su propio token MCP (POST /api/auth/mcp-token): ve exactamente lo que su rol y permisos permiten.
/// </summary>
public static class McpEndpoints
{
    const string Scope = "mcp";
    static readonly string[] Versiones = ["2025-06-18", "2025-03-26", "2024-11-05"];
    const int MaxChars = 60_000;
    // Campos pesados o sensibles que nunca le sirven a un asistente (imágenes en base64, HTML de contratos).
    static readonly HashSet<string> Omitir = new(["contrato_html", "comprobante_url", "avatar_url", "password", "token_version"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Además de la lista: todo campo que sea un token, hash, secreto o clave (invitation_token, qr_token, *_hash…) se omite.</summary>
    static bool Sensible(string k) =>
        Omitir.Contains(k) || k.EndsWith("_token", StringComparison.OrdinalIgnoreCase) || k.EndsWith("_hash", StringComparison.OrdinalIgnoreCase)
        || k.Contains("secret", StringComparison.OrdinalIgnoreCase) || k.Contains("password", StringComparison.OrdinalIgnoreCase);

    public static void Map(WebApplication app)
    {
        app.MapPost("/mcp", H(Rpc)).AddEndpointFilter(McpAuth);
        app.MapGet("/mcp", () => Results.StatusCode(405));
        app.MapDelete("/mcp", () => Results.StatusCode(405));
        // Token de larga duración y de un solo propósito: sirve únicamente en /mcp, nunca como sesión de la app.
        app.MapPost("/api/auth/mcp-token", H(async c =>
        {
            var me = c.Me();
            var p = (JsonObject)(me.Raw ?? throw new AppError("Token inválido o expirado", 401)).DeepClone();
            p["scope"] = Scope;
            return Api.Data(new Dictionary<string, object?> { ["token"] = Jwt.Create(p, Env.Get("MCP_TOKEN_EXPIRES_IN", "90d")), ["expira_en"] = Env.Get("MCP_TOKEN_EXPIRES_IN", "90d") });
        })).Auth();
    }

    static async ValueTask<object?> McpAuth(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var c = ctx.HttpContext;
        var h = c.Request.Headers.Authorization.ToString();
        var raw = h.StartsWith("Bearer ") ? h[7..] : null;
        var p = Jwt.Verify(raw);
        // 401 con WWW-Authenticate: así los clientes MCP (Gemini, ChatGPT, Claude.ai) descubren el OAuth y abren el inicio de sesión.
        IResult No(string m)
        {
            c.Response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{McpOAuth.Emisor(c)}/.well-known/oauth-protected-resource\"";
            return Api.Fail(m, 401);
        }
        if (p == null || Js.Str(p["scope"]) != Scope) return No("Token MCP inválido o expirado");
        var id = Js.Str(p["id"]) ?? "";
        Row actual;
        try { actual = await Guards.SesionVigente(id, p); }
        catch (AppError) { return No("Token MCP inválido o expirado"); }
        c.Items["__mcp"] = p;
        c.Items["__mcp_rol"] = actual.S("rol") ?? "";
        return await next(ctx);
    }

    static async Task<IResult> Rpc(HttpContext c)
    {
        JsonNode? msg;
        try { msg = await JsonNode.ParseAsync(c.Request.Body); }
        catch (JsonException) { return Respuesta(null, Error(-32700, "JSON inválido")); }
        if (msg is not JsonObject req) return Respuesta(null, Error(-32600, "Solicitud inválida"));

        var id = req["id"]?.DeepClone();
        var method = Js.Str(req["method"]) ?? "";
        // Notificaciones (sin id): se aceptan sin cuerpo.
        if (req["id"] is null) return Results.StatusCode(202);

        try
        {
            var rol = (string)c.Items["__mcp_rol"]!;
            switch (method)
            {
                case "initialize":
                    var pedida = Js.Str(req["params"]?["protocolVersion"]);
                    return Respuesta(id, null, new JsonObject
                    {
                        ["protocolVersion"] = Versiones.Contains(pedida) ? pedida : Versiones[0],
                        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                        ["serverInfo"] = new JsonObject { ["name"] = "nethrent", ["version"] = "1.0.0" },
                        ["instructions"] = "Consulta de solo lectura de rentas, pagos, inquilinos y departamentos. No puede modificar nada. Montos en pesos mexicanos. Para '¿a quién cobro?' o mensajes de cobranza usa morosos; para vencimientos, contratos_por_vencer y pagos_de_la_semana; para el mes, resumen_del_mes; para gráficas, las herramientas grafica_* (devuelven datos y un enlace a una imagen).",
                    });
                case "ping":
                    return Respuesta(id, null, new JsonObject());
                case "tools/list":
                    return Respuesta(id, null, new JsonObject
                    {
                        ["tools"] = new JsonArray(McpCatalogo.Todas.Where(t => McpCatalogo.Visible(t, rol)).Select(Esquema).ToArray<JsonNode?>()),
                    });
                case "tools/call":
                    return Respuesta(id, null, await Llamar(c, rol, req["params"] as JsonObject));
                default:
                    return Respuesta(id, Error(-32601, $"Método no soportado: {method}"));
            }
        }
        catch (AppError e) { return Respuesta(id, Error(-32602, e.Message)); }
    }

    static JsonObject Esquema(McpTool t)
    {
        var props = new JsonObject();
        foreach (var p in t.Params)
            props[p.Name] = new JsonObject { ["type"] = p.Kind == "integer" ? "integer" : "string", ["description"] = p.Desc };
        var schema = new JsonObject { ["type"] = "object", ["properties"] = props };
        var req = t.Params.Where(p => p.Required).Select(p => (JsonNode)p.Name).ToArray();
        if (req.Length > 0) schema["required"] = new JsonArray(req);
        return new JsonObject
        {
            ["name"] = t.Name, ["description"] = t.Desc, ["inputSchema"] = schema,
            ["annotations"] = new JsonObject { ["readOnlyHint"] = true, ["destructiveHint"] = false, ["openWorldHint"] = false },
        };
    }

    static async Task<JsonObject> Llamar(HttpContext c, string rol, JsonObject? prm)
    {
        var nombre = Js.Str(prm?["name"]) ?? "";
        var tool = McpCatalogo.Buscar(nombre);
        if (tool is null || !McpCatalogo.Visible(tool, rol)) throw new AppError($"Herramienta desconocida: {nombre}", 400);
        var args = prm?["arguments"] as JsonObject ?? new JsonObject();

        var p = (JsonObject)c.Items["__mcp"]!;
        var userId = Js.Str(p["id"]) ?? "";
        // Tope de consultas por persona (cada una dispara varias llamadas internas).
        if (!RateLimits.Mcp.Hit($"mcp:{userId}")) throw new AppError(RateLimits.Mcp.Message, 429);

        var r = await Ejecutar(c, rol, tool, args);
        // Bitácora: quién consultó qué (nunca el resultado). Solo parámetros DECLARADOS por la herramienta, sin caracteres de control
        // y truncados: el texto del llamante no puede ni inflar ni hacer fallar el registro.
        var visibles = new JsonObject();
        foreach (var prm2 in tool.Params)
            if (args[prm2.Name] is JsonValue jv)
            {
                var limpio = new string(jv.ToString().Where(ch => !char.IsControl(ch)).ToArray());
                visibles[prm2.Name] = limpio.Length > 100 ? limpio[..100] + "…" : limpio;
            }
        await Audit.Log(new AuthUser { Id = userId }, Api.Ip(c), "mcp", "consulta", null!, null,
            new { herramienta = tool.Name, parametros = visibles, ok = r["isError"]?.GetValue<bool>() != true });
        return r;
    }

    static async Task<JsonObject> Ejecutar(HttpContext c, string rol, McpTool tool, JsonObject args)
    {
        var ruta = tool.Path; var query = new List<string>();
        foreach (var p in tool.Params)
        {
            var v = args[p.Name] is JsonValue jv ? jv.ToString().Trim() : null;
            if (string.IsNullOrEmpty(v)) { if (p.Required) return Texto($"Falta el parámetro '{p.Name}'.", true); continue; }
            if (v.Length > 100) return Texto($"El parámetro '{p.Name}' es demasiado largo.", true);
            if (p.Kind == "uuid" && !Guid.TryParse(v, out _)) return Texto($"'{p.Name}' debe ser un id (uuid) válido.", true);
            if (p.Kind == "integer" && !int.TryParse(v, out _)) return Texto($"'{p.Name}' debe ser un número entero.", true);
            var cod = Uri.EscapeDataString(v);
            if (p.InPath) ruta = ruta.Replace("{" + p.Name + "}", cod); else query.Add($"{p.Name}={cod}");
        }
        if (query.Count > 0) ruta += "?" + string.Join('&', query);

        try
        {
            JsonNode? dato;
            if (tool.Handler is { } h)
            {
                var ctx = new McpCtx(r => Obtener(c, r), rol, Js.Str(((JsonObject)c.Items["__mcp"]!)["id"]) ?? "", McpOAuth.Emisor(c));
                dato = await h(ctx, args);
            }
            else dato = await Obtener(c, ruta);
            var txt = Limpiar(dato)?.ToJsonString(Api.JsonOpts) ?? "null";
            if (txt.Length > MaxChars) txt = txt[..MaxChars] + "\n…(resultado recortado; usa filtros para acotar la consulta)";
            return Texto(txt, false);
        }
        catch (AppError e) { return Texto(e.Message, true); }
    }

    /// <summary>GET a la propia API con una sesión de 60 s construida con los datos ya verificados del token MCP; la API decide qué puede ver.</summary>
    static async Task<JsonNode?> Obtener(HttpContext c, string ruta)
    {
        var sesion = (JsonObject)((JsonObject)c.Items["__mcp"]!).DeepClone();
        sesion.Remove("scope");
        var http = ((McpHttp)c.RequestServices.GetRequiredService(typeof(McpHttp)))();
        using var rq = new HttpRequestMessage(HttpMethod.Get, ruta);
        rq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Jwt.Create(sesion, "60s"));
        if (Api.Ip(c) is { } ip) rq.Headers.TryAddWithoutValidation("X-Forwarded-For", ip);
        using var rs = await http.SendAsync(rq);
        var cuerpo = await rs.Content.ReadAsStringAsync();

        JsonNode? json = null;
        try { json = JsonNode.Parse(cuerpo); } catch (JsonException) { }
        if (!rs.IsSuccessStatusCode)
        {
            var m = Js.Str(json?["message"]) ?? rs.StatusCode.ToString();
            throw new AppError(rs.StatusCode == HttpStatusCode.Forbidden ? $"Sin permiso: {m}" : m, (int)rs.StatusCode);
        }
        return json is JsonObject o && o.ContainsKey("success") ? QuitarSuccess(o) : json;
    }

    static JsonNode? QuitarSuccess(JsonObject o)
    {
        // {success,data[,total]} → data (o el objeto sin 'success' si no hay 'data').
        if (o["data"] is { } d && o.Count <= 3) { var x = d.DeepClone(); return x; }
        var copia = (JsonObject)o.DeepClone(); copia.Remove("success"); return copia;
    }

    /// <summary>Quita campos pesados/sensibles EN EL LUGAR (reasignar un nodo que ya tiene padre lanza excepción).</summary>
    static JsonNode? Limpiar(JsonNode? n)
    {
        switch (n)
        {
            case JsonObject o:
                foreach (var k in o.Select(kv => kv.Key).ToList())
                {
                    if (Sensible(k)) o.Remove(k); else Limpiar(o[k]);
                }
                return o;
            case JsonArray a:
                foreach (var x in a) Limpiar(x);
                return a;
            default: return n;
        }
    }

    static JsonObject Texto(string t, bool error) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = t }),
        ["isError"] = error,
    };

    static JsonObject Error(int code, string message) => new() { ["code"] = code, ["message"] = message };

    static IResult Respuesta(JsonNode? id, JsonObject? error, JsonObject? result = null)
    {
        var r = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id };
        if (error is not null) r["error"] = error; else r["result"] = result;
        return Results.Text(r.ToJsonString(Api.JsonOpts), "application/json; charset=utf-8");
    }
}
