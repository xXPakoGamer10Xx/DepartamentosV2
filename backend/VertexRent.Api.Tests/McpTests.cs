using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace VertexRent.Api.Tests;

/// <summary>MCP de solo lectura: alcance del token, permisos por rol y aislamiento entre propietarios.</summary>
[Collection("api")]
public sealed class McpTests(ApiFixture api)
{
    async Task<string> TokenMcp(ApiFixture.Session s)
    {
        var (st, b) = await s.Post("/api/auth/mcp-token");
        Assert.Equal(HttpStatusCode.OK, st);
        return b!["data"]!["token"]!.GetValue<string>();
    }

    async Task<(HttpStatusCode Status, JsonNode? Body)> Rpc(string? token, string method, object? prm = null, int id = 1)
    {
        var http = api.NewClient();
        if (token != null) http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var res = await http.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id, method, @params = prm });
        var txt = await res.Content.ReadAsStringAsync();
        JsonNode? json = null; try { json = JsonNode.Parse(txt); } catch { }
        return (res.StatusCode, json);
    }

    async Task<(bool Error, string Texto)> Tool(string token, string name, object? args = null)
    {
        var (st, b) = await Rpc(token, "tools/call", new { name, arguments = args ?? new { } });
        Assert.Equal(HttpStatusCode.OK, st);
        var r = b!["result"]!;
        return (r["isError"]!.GetValue<bool>(), r["content"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task Token_mcp_solo_sirve_en_mcp_y_la_sesion_normal_no_sirve_en_mcp()
    {
        var a = await api.RegisterAdmin();
        var t = await TokenMcp(a);

        Assert.Equal(HttpStatusCode.OK, (await Rpc(t, "ping")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Rpc(a.Token, "ping")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Rpc(null, "ping")).Status);

        var http = api.NewClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", t);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/inquilinos")).StatusCode);
        // y no se puede encadenar: con un token MCP no se emite otro
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsJsonAsync("/api/auth/mcp-token", new { })).StatusCode);
    }

    [Fact]
    public async Task Initialize_y_lista_de_herramientas_segun_el_rol()
    {
        var a = await api.RegisterAdmin();
        var inq = await api.InviteUser(a, "inquilino");

        var (_, init) = await Rpc(await TokenMcp(a), "initialize", new { protocolVersion = "2025-06-18" });
        Assert.Equal("2025-06-18", init!["result"]!["protocolVersion"]!.GetValue<string>());

        var admin = (await Rpc(await TokenMcp(a), "tools/list")).Body!["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToList();
        Assert.Contains("listar_inquilinos", admin);
        Assert.DoesNotContain("mi_departamento", admin);

        var paraInq = (await Rpc(await TokenMcp(inq), "tools/list")).Body!["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToList();
        Assert.Contains("mi_departamento", paraInq);
        Assert.DoesNotContain("listar_inquilinos", paraInq);

        // todas son de solo lectura
        Assert.All((await Rpc(await TokenMcp(a), "tools/list")).Body!["result"]!["tools"]!.AsArray(),
            t => Assert.True(t!["annotations"]!["readOnlyHint"]!.GetValue<bool>()));
    }

    [Fact]
    public async Task Admin_consulta_sus_datos_y_otro_admin_no_los_ve()
    {
        var a = await api.RegisterAdmin();
        var id = await api.CreateInquilino(a, 1);
        var ta = await TokenMcp(a);

        var (err, txt) = await Tool(ta, "listar_inquilinos");
        Assert.False(err);
        Assert.Contains("Inquilino Prueba", txt);
        Assert.DoesNotContain("contrato_html", txt);
        Assert.DoesNotContain("invitation_token", txt);
        Assert.DoesNotContain("invitation_token", (await Tool(ta, "detalle_inquilino", new { id })).Texto);
        Assert.False((await Tool(ta, "detalle_inquilino", new { id })).Error);
        Assert.False((await Tool(ta, "saldo_de_renta", new { id })).Error);

        var b = await api.RegisterAdmin();
        var tb = await TokenMcp(b);
        Assert.DoesNotContain("Inquilino Prueba", (await Tool(tb, "listar_inquilinos")).Texto);
        Assert.True((await Tool(tb, "detalle_inquilino", new { id })).Error);
        Assert.True((await Tool(tb, "saldo_de_renta", new { id })).Error);
    }

    [Fact]
    public async Task Colaborador_sin_permiso_no_obtiene_datos_y_el_inquilino_solo_lo_suyo()
    {
        var a = await api.RegisterAdmin();
        var id = await api.CreateInquilino(a, 1);
        var otro = await api.CreateInquilino(a, 2);

        var colab = await api.InviteUser(a, "cobrador", new[] { "inquilinos" });
        var tc = await TokenMcp(colab);
        Assert.False((await Tool(tc, "listar_inquilinos")).Error);
        var (e, msg) = await Tool(tc, "resumen_de_deuda");
        Assert.True(e); Assert.StartsWith("Sin permiso", msg);

        var inq = await api.InviteUser(a, "inquilino");
        await a.Put($"/api/inquilinos/{id}/vincular-usuario", new { usuario_id = inq.Id });
        var ti = await TokenMcp(inq);
        Assert.False((await Tool(ti, "mi_departamento")).Error);
        Assert.False((await Tool(ti, "saldo_de_renta", new { id })).Error);
        Assert.True((await Tool(ti, "saldo_de_renta", new { id = otro })).Error);   // el de otro departamento
        Assert.True((await Rpc(ti, "tools/call", new { name = "listar_inquilinos", arguments = new { } })).Body!["error"] != null); // ni la ve
    }

    [Fact]
    public async Task Parametros_invalidos_y_herramientas_desconocidas_se_rechazan()
    {
        var a = await api.RegisterAdmin();
        var t = await TokenMcp(a);
        Assert.True((await Tool(t, "detalle_inquilino", new { id = "../../api/usuarios" })).Error);
        Assert.True((await Tool(t, "detalle_inquilino")).Error);
        Assert.True((await Tool(t, "detalle_departamento", new { numero = "1; DROP" })).Error);
        Assert.NotNull((await Rpc(t, "tools/call", new { name = "borrar_todo" })).Body!["error"]);
        Assert.NotNull((await Rpc(t, "metodo/raro")).Body!["error"]);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await api.NewClient().GetAsync("/mcp")).StatusCode);
    }

    [Fact]
    public async Task Cambiar_la_contrasena_invalida_el_token_mcp()
    {
        var a = await api.RegisterAdmin();
        var t = await TokenMcp(a);
        Assert.Equal(HttpStatusCode.OK, (await Rpc(t, "ping")).Status);
        Assert.Equal(HttpStatusCode.OK, (await a.Post("/api/auth/change-password", new { passwordActual = "Contrasena-123", passwordNueva = "Otra-contrasena-456" })).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Rpc(t, "ping")).Status);
    }
}
