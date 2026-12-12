using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;

namespace VertexRent.Api.Tests;

/// <summary>OAuth del MCP (lo que usan Gemini, ChatGPT y Claude.ai): descubrimiento, registro, PKCE y refresh.</summary>
[Collection("api")]
public sealed class McpOAuthTests(ApiFixture api)
{
    const string Redirect = "https://asistente.example/callback";

    static (string Verifier, string Challenge) Pkce()
    {
        var v = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var c = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(v))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return (v, c);
    }

    async Task<string> RegistrarCliente(HttpClient http)
    {
        var res = await http.PostAsJsonAsync("/oauth/register", new { client_name = "Gemini de prueba", redirect_uris = new[] { Redirect } });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return JsonNode.Parse(await res.Content.ReadAsStringAsync())!["client_id"]!.GetValue<string>();
    }

    static FormUrlEncodedContent Form(params (string, string)[] kv) => new(kv.Select(x => new KeyValuePair<string, string>(x.Item1, x.Item2)));

    static Task<HttpResponseMessage> Autorizar(HttpClient http, string cid, string challenge, string email, string pass, string state = "xyz") =>
        http.PostAsync("/oauth/authorize", Form(("response_type", "code"), ("code_challenge_method", "S256"), ("client_id", cid), ("redirect_uri", Redirect),
            ("code_challenge", challenge), ("state", state), ("email", email), ("password", pass)));

    static async Task<JsonNode> Canjear(HttpClient http, params (string, string)[] kv) =>
        JsonNode.Parse(await (await http.PostAsync("/oauth/token", Form(kv))).Content.ReadAsStringAsync())!;

    [Fact]
    public async Task Sin_token_el_401_apunta_al_descubrimiento_y_los_documentos_existen()
    {
        var http = api.NewClient();
        var res = await http.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "ping" });
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        Assert.Contains("resource_metadata=", res.Headers.WwwAuthenticate.ToString());

        var recurso = JsonNode.Parse(await http.GetStringAsync("/.well-known/oauth-protected-resource"))!;
        Assert.EndsWith("/mcp", recurso["resource"]!.GetValue<string>());
        var srv = JsonNode.Parse(await http.GetStringAsync("/.well-known/oauth-authorization-server"))!;
        Assert.EndsWith("/oauth/token", srv["token_endpoint"]!.GetValue<string>());
        Assert.EndsWith("/oauth/register", srv["registration_endpoint"]!.GetValue<string>());
        Assert.Equal("S256", srv["code_challenge_methods_supported"]![0]!.GetValue<string>());
    }

    [Fact]
    public async Task Flujo_completo_login_pkce_token_mcp_y_refresh()
    {
        var a = await api.RegisterAdmin();
        await api.CreateInquilino(a, 1);
        var http = api.NewClientNoRedirect();
        var cid = await RegistrarCliente(http);
        var (verifier, challenge) = Pkce();

        // La página de acceso se muestra y no se puede incrustar en otros sitios
        var q = $"/oauth/authorize?response_type=code&code_challenge_method=S256&client_id={Uri.EscapeDataString(cid)}&redirect_uri={Uri.EscapeDataString(Redirect)}&code_challenge={challenge}&state=xyz";
        var pag = await http.GetAsync(q);
        Assert.Equal(HttpStatusCode.OK, pag.StatusCode);
        Assert.Contains("DENY", pag.Headers.GetValues("X-Frame-Options"));
        Assert.Contains("Solo lectura", await pag.Content.ReadAsStringAsync());

        // Contraseña incorrecta: vuelve al formulario sin código
        var mal = await Autorizar(http, cid, challenge, a.Email, "incorrecta");
        Assert.Equal(HttpStatusCode.Unauthorized, mal.StatusCode);

        // Correcta: redirige al asistente con code y el mismo state
        var ok = await Autorizar(http, cid, challenge, a.Email, "Contrasena-123");
        Assert.Equal(HttpStatusCode.Redirect, ok.StatusCode);
        var loc = ok.Headers.Location!;
        Assert.StartsWith(Redirect, loc.ToString());
        var qs = HttpUtility.ParseQueryString(loc.Query);
        Assert.Equal("xyz", qs["state"]);
        var code = qs["code"]!;

        // Verifier equivocado y redirect distinto fallan; el correcto canjea
        Assert.Equal("invalid_grant", (await Canjear(http, ("grant_type", "authorization_code"), ("code", code), ("client_id", cid), ("redirect_uri", Redirect), ("code_verifier", Pkce().Verifier)))["error"]!.GetValue<string>());
        var t = await Canjear(http, ("grant_type", "authorization_code"), ("code", code), ("client_id", cid), ("redirect_uri", Redirect), ("code_verifier", verifier));
        var access = t["access_token"]!.GetValue<string>();
        Assert.Equal("Bearer", t["token_type"]!.GetValue<string>());

        // El código es de un solo uso
        Assert.Equal("invalid_grant", (await Canjear(http, ("grant_type", "authorization_code"), ("code", code), ("client_id", cid), ("redirect_uri", Redirect), ("code_verifier", verifier)))["error"]!.GetValue<string>());

        // El access token funciona en /mcp y ve los datos de quien inició sesión
        var mcp = api.NewClient();
        mcp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", access);
        var r = await mcp.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = "listar_inquilinos", arguments = new { } } });
        Assert.Contains("Inquilino Prueba", await r.Content.ReadAsStringAsync());
        // pero NO sirve como sesión de la app
        Assert.Equal(HttpStatusCode.Unauthorized, (await mcp.GetAsync("/api/inquilinos")).StatusCode);

        // Refresh
        var t2 = await Canjear(http, ("grant_type", "refresh_token"), ("refresh_token", t["refresh_token"]!.GetValue<string>()), ("client_id", cid));
        Assert.NotNull(t2["access_token"]);
        // y el refresh de otro cliente no sirve
        Assert.Equal("invalid_grant", (await Canjear(http, ("grant_type", "refresh_token"), ("refresh_token", t["refresh_token"]!.GetValue<string>()), ("client_id", "otro")))["error"]!.GetValue<string>());

        // Cambiar la contraseña invalida access y refresh
        Assert.Equal(HttpStatusCode.OK, (await a.Post("/api/auth/change-password", new { passwordActual = "Contrasena-123", passwordNueva = "Otra-contrasena-456" })).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await mcp.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "ping" })).StatusCode);
        Assert.Equal("invalid_grant", (await Canjear(http, ("grant_type", "refresh_token"), ("refresh_token", t2["refresh_token"]!.GetValue<string>()), ("client_id", cid)))["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task Registro_acepta_las_seis_redirecciones_que_manda_Gemini_y_rechaza_mas_de_diez()
    {
        var http = api.NewClientNoRedirect();
        var google = new[] { "sandbox", "test", "" }.SelectMany(h => new[] { "r", "a" }.Select(t =>
            $"https://oauth-redirect{(h == "" ? "" : "-" + h)}.googleusercontent.com/{t}/user_bound_custom-mcp-abc123")).ToArray();
        Assert.Equal(6, google.Length);
        Assert.Equal(HttpStatusCode.Created, (await http.PostAsJsonAsync("/oauth/register", new { client_name = "Gemini", redirect_uris = google })).StatusCode);
        var once = Enumerable.Range(0, 11).Select(i => $"https://x{i}.example/cb").ToArray();
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync("/oauth/register", new { redirect_uris = once })).StatusCode);
    }

    [Fact]
    public async Task Registro_y_autorizacion_rechazan_redirecciones_inseguras_o_no_registradas()
    {
        var http = api.NewClientNoRedirect();
        foreach (var uri in new[] { "https://usuario:clave@x.example/cb", "http://evil.example/cb", "javascript:alert(1)", "https://x.example/cb#frag", "relativo" })
            Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync("/oauth/register", new { redirect_uris = new[] { uri } })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await http.PostAsJsonAsync("/oauth/register", new { redirect_uris = new[] { "http://localhost:8080/cb" } })).StatusCode);

        var cid = await RegistrarCliente(http);
        var (_, ch) = Pkce();
        // redirect_uri distinto al registrado, client_id falso o sin PKCE: no se muestra el formulario
        foreach (var url in new[]
        {
            $"/oauth/authorize?response_type=code&code_challenge_method=S256&client_id={Uri.EscapeDataString(cid)}&redirect_uri={Uri.EscapeDataString("https://evil.example/cb")}&code_challenge={ch}",
            $"/oauth/authorize?response_type=code&code_challenge_method=S256&client_id=falso&redirect_uri={Uri.EscapeDataString(Redirect)}&code_challenge={ch}",
            $"/oauth/authorize?response_type=code&client_id={Uri.EscapeDataString(cid)}&redirect_uri={Uri.EscapeDataString(Redirect)}",
        })
            Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync(url)).StatusCode);

        // XSS: el nombre del cliente se escapa en la página
        var xss = await http.PostAsJsonAsync("/oauth/register", new { client_name = "<script>alert(1)</script>", redirect_uris = new[] { Redirect } });
        var cx = JsonNode.Parse(await xss.Content.ReadAsStringAsync())!["client_id"]!.GetValue<string>();
        var html = await (await http.GetAsync($"/oauth/authorize?response_type=code&code_challenge_method=S256&client_id={Uri.EscapeDataString(cx)}&redirect_uri={Uri.EscapeDataString(Redirect)}&code_challenge={ch}")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("<script>alert(1)", html);
        // dominio desconocido: advertencia visible con el destino como identidad
        Assert.Contains("Aplicación no verificada", html);
        Assert.Contains("asistente.example", html);
    }
}
