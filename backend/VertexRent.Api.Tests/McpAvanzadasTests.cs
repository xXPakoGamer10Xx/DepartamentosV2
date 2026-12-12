using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace VertexRent.Api.Tests;

/// <summary>Herramientas combinadas del MCP (morosos, vencimientos, resumen), gráficas SVG y bitácora de consultas.</summary>
[Collection("api")]
public sealed class McpAvanzadasTests(ApiFixture api)
{
    async Task<string> Token(ApiFixture.Session s) =>
        (await s.Post("/api/auth/mcp-token")).Body!["data"]!["token"]!.GetValue<string>();

    async Task<(bool Error, string Texto)> Tool(string token, string name, object? args = null)
    {
        var http = api.NewClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var res = await http.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name, arguments = args ?? new { } } });
        var cuerpo = JsonNode.Parse(await res.Content.ReadAsStringAsync())!;
        // una herramienta que ese rol no ve responde con un error JSON-RPC, no con resultado
        if (cuerpo["result"] is not { } r) return (true, cuerpo["error"]!["message"]!.GetValue<string>());
        return (r["isError"]!.GetValue<bool>(), r["content"]![0]!["text"]!.GetValue<string>());
    }

    async Task<JsonNode> Ok(string token, string name, object? args = null)
    {
        var (err, txt) = await Tool(token, name, args);
        Assert.False(err, txt);
        return JsonNode.Parse(txt)!;
    }

    [Fact]
    public async Task Morosos_lista_con_dias_de_atraso_y_respeta_aislamiento_y_permisos()
    {
        var a = await api.RegisterAdmin();
        await api.CreateInquilino(a, 1, 5000m, mesesAtras: 3);
        var m = await Ok(await Token(a), "morosos");
        Assert.True(m["total_morosos"]!.GetValue<int>() >= 1);
        var fila = m["morosos"]![0]!;
        Assert.Equal("Inquilino Prueba", fila["nombre"]!.GetValue<string>());
        Assert.True(fila["dias_desde_el_vencimiento"]!.GetValue<int>() > 0);
        Assert.True(fila["renta_vencida"]!.GetValue<decimal>() > 0);

        // otro propietario no ve nada
        var b = await api.RegisterAdmin();
        Assert.Equal(0, (await Ok(await Token(b), "morosos"))["total_morosos"]!.GetValue<int>());

        // colaborador sin permiso 'pagos' no obtiene la lista
        var colab = await api.InviteUser(a, "cobrador", new[] { "inquilinos" });
        var (err, txt) = await Tool(await Token(colab), "morosos");
        Assert.True(err); Assert.StartsWith("Sin permiso", txt);
    }

    [Fact]
    public async Task Contratos_por_vencer_y_pagos_de_la_semana_y_resumen_del_mes()
    {
        var a = await api.RegisterAdmin();
        await api.CreateInquilino(a, 1, 5000m, mesesAtras: 1);
        var t = await Token(a);

        Assert.Equal(1, (await Ok(t, "contratos_por_vencer", new { dias = 400 }))["total"]!.GetValue<int>());
        Assert.Equal(0, (await Ok(t, "contratos_por_vencer", new { dias = 30 }))["total"]!.GetValue<int>());

        // el día de pago (5) siempre cae dentro de los próximos 31 días y nada se ha pagado
        Assert.Equal(1, (await Ok(t, "pagos_de_la_semana", new { dias = 31 }))["total"]!.GetValue<int>());

        var r = await Ok(t, "resumen_del_mes");
        Assert.Equal(1, r["inquilinos_activos"]!.GetValue<int>());
        Assert.Equal(5000m, r["renta_esperada_del_mes"]!.GetValue<decimal>());
        Assert.Equal(0m, r["cobrado_del_mes"]!.GetValue<decimal>());
        Assert.Equal(1, r["sin_pago"]!.GetValue<int>());
    }

    [Fact]
    public async Task Datos_para_pagar_admin_por_depto_e_inquilino_el_suyo()
    {
        var a = await api.RegisterAdmin();
        var id = await api.CreateInquilino(a, 3, 4200m);
        var t = await Token(a);

        Assert.True((await Tool(t, "datos_para_pagar")).Error);            // admin sin depto
        var d = await Ok(t, "datos_para_pagar", new { depto = 3 });
        Assert.Equal(4200m, d["renta_mensual"]!.GetValue<decimal>());

        // colaborador sin permisos de cobranza no obtiene la CLABE; con 'cuentas' sí
        var sin = await api.InviteUser(a, "cobrador", new[] { "inquilinos" });
        var (e, m) = await Tool(await Token(sin), "datos_para_pagar", new { depto = 3 });
        Assert.True(e); Assert.StartsWith("Sin permiso", m);
        var con = await api.InviteUser(a, "cobrador", new[] { "cuentas", "inquilinos" });
        Assert.False((await Tool(await Token(con), "datos_para_pagar", new { depto = 3 })).Error);

        var inq = await api.InviteUser(a, "inquilino");
        await a.Put($"/api/inquilinos/{id}/vincular-usuario", new { usuario_id = inq.Id });
        var propio = await Ok(await Token(inq), "datos_para_pagar");
        Assert.Equal(4200m, propio["renta_mensual"]!.GetValue<decimal>());
    }

    [Fact]
    public async Task Grafica_es_un_svg_publico_firmado_que_no_se_puede_alterar()
    {
        var a = await api.RegisterAdmin();
        await api.CreateInquilino(a, 1, 5000m, mesesAtras: 3);
        var t = await Token(a);

        var g = await Ok(t, "grafica_deuda_por_departamento");
        Assert.Equal("Depto 1", g["datos"]![0]!["etiqueta"]!.GetValue<string>());
        var url = new Uri(g["grafica_url"]!.GetValue<string>());

        var http = api.NewClient();   // sin credenciales
        var res = await http.GetAsync(url.PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.StartsWith("image/svg+xml", res.Content.Headers.ContentType!.MediaType + "");
        var svg = await res.Content.ReadAsStringAsync();
        Assert.StartsWith("<svg", svg); Assert.Contains("Depto 1", svg);
        Assert.Contains("default-src 'none'", res.Headers.GetValues("Content-Security-Policy").Single());

        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(url.PathAndQuery + "x")).StatusCode);                    // firma alterada
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/mcp/grafica?t=" + Uri.EscapeDataString(t))).StatusCode); // otro tipo de token
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/mcp/grafica")).StatusCode);

        var ing = await Ok(t, "grafica_ingresos_mensuales", new { year = DateTime.Today.Year });
        Assert.Equal(12, ing["datos"]!.AsArray().Count);
    }

    [Fact]
    public void Svg_escapa_los_textos()
    {
        var svg = McpGraficas.Dibujar("<script>alert(1)</script>", ["<img onerror=x>", "b"], [10, 20]);
        Assert.DoesNotContain("<script>", svg); Assert.DoesNotContain("<img", svg);
        Assert.Contains("&lt;script&gt;", svg);
    }

    [Fact]
    public async Task Bitacora_registra_las_consultas_y_solo_la_ve_el_admin_de_ese_equipo()
    {
        var a = await api.RegisterAdmin();
        await api.CreateInquilino(a, 1);
        var ta = await Token(a);
        await Ok(ta, "listar_inquilinos", new { search = "Prueba" });
        await Tool(ta, "detalle_inquilino", new { id = Guid.NewGuid().ToString() });   // falla: queda como error

        var b = await Ok(ta, "bitacora_mcp");
        var txt = b.ToJsonString();
        Assert.Contains("listar_inquilinos", txt); Assert.Contains("Prueba", txt); Assert.Contains("\"error\"", txt);
        Assert.DoesNotContain("Inquilino Prueba", txt);   // se registra la consulta, nunca el resultado

        // solo parámetros declarados, sin caracteres de control y truncados; un texto raro no hace fallar el registro
        await Tool(ta, "listar_inquilinos", new { search = "ab\u0000cd" + new string('x', 500), no_declarado = "SECRETO-EXTRA" });
        var b2 = (await Ok(ta, "bitacora_mcp")).ToJsonString();
        Assert.DoesNotContain("SECRETO-EXTRA", b2); Assert.DoesNotContain("no_declarado", b2);
        Assert.Contains("abcd", b2); Assert.DoesNotContain(new string('x', 200), b2);

        // otro admin no ve la bitácora ajena
        var otro = await api.RegisterAdmin();
        Assert.DoesNotContain("listar_inquilinos", (await Ok(await Token(otro), "bitacora_mcp")).ToJsonString());

        // colaborador: la herramienta existe pero responde que es solo admin; el inquilino ni la ve
        var colab = await api.InviteUser(a, "cobrador", new[] { "pagos" });
        var (err, msg) = await Tool(await Token(colab), "bitacora_mcp");
        Assert.True(err); Assert.Contains("administrador", msg);
        var inq = await api.InviteUser(a, "inquilino");
        Assert.True((await Tool(await Token(inq), "bitacora_mcp")).Error);
    }
}
