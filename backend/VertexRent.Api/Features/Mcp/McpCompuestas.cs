using System.Globalization;
using System.Text.Json.Nodes;

namespace VertexRent.Api;

internal delegate Task<JsonNode?> McpHandler(McpCtx x, JsonObject args);

/// <summary>Contexto de una herramienta combinada: pide datos a la propia API con la sesión de quien pregunta (permisos incluidos).</summary>
internal sealed class McpCtx(Func<string, Task<JsonNode?>> get, string rol, string userId, string emisor)
{
    public string Rol { get; } = rol;
    public string UserId { get; } = userId;
    public string Emisor { get; } = emisor;
    /// <summary>Hoy en hora de Ciudad de México (la renta vence por día calendario local).</summary>
    public DateTime Hoy { get; } = TimeZoneInfo.ConvertTime(DateTime.UtcNow, Js.Cdmx).Date;
    /// <summary>GET a la API; si no hay permiso o falla, lanza AppError con el motivo.</summary>
    public Task<JsonNode?> Get(string ruta) => get(ruta);
    /// <summary>Igual, pero devuelve null si falta permiso (datos opcionales).</summary>
    public async Task<JsonNode?> TryGet(string ruta) { try { return await get(ruta); } catch (AppError) { return null; } }
}

/// <summary>Herramientas que combinan varias consultas y calculan lo que pregunta el dueño: a quién cobrar, qué vence, cómo va el mes.</summary>
internal static class McpCompuestas
{
    static readonly string[] Meses = ["Ene", "Feb", "Mar", "Abr", "May", "Jun", "Jul", "Ago", "Sep", "Oct", "Nov", "Dic"];

    // ── utilidades ──────────────────────────────────────────────────────────
    static decimal Num(JsonNode? n) => n is JsonValue v && decimal.TryParse(v.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? d : 0m;
    static string? Txt(JsonNode? n) => n is JsonValue v ? v.ToString() : null;
    static int Entero(JsonObject a, string k, int def, int min, int max) =>
        int.TryParse(Txt(a[k]), out var v) ? Math.Clamp(v, min, max) : def;
    static DateTime? Fecha(JsonNode? n) =>
        Txt(n) is { Length: >= 10 } s && DateTime.TryParseExact(s[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
    static int DiaDePago(JsonNode? fechaPago)
    {
        var digitos = new string((Txt(fechaPago) ?? "").SkipWhile(ch => !char.IsDigit(ch)).TakeWhile(char.IsDigit).ToArray());
        return int.TryParse(digitos, out var d) ? Math.Clamp(d, 1, 31) : 1;
    }
    static DateTime DiaEnMes(int y, int m, int dia) => new(y, m, Math.Min(dia, DateTime.DaysInMonth(y, m)));
    static JsonArray Arr(IEnumerable<JsonObject> xs) => new(xs.ToArray<JsonNode?>());

    /// <summary>Inquilinos activos por id (null si la cuenta no tiene permiso 'inquilinos').</summary>
    static async Task<Dictionary<string, JsonObject>?> Activos(McpCtx x, bool obligatorio)
    {
        var n = obligatorio ? await x.Get("/api/inquilinos?estado=activo") : await x.TryGet("/api/inquilinos?estado=activo");
        if (n is not JsonArray a) return null;
        return a.OfType<JsonObject>().Where(o => Txt(o["id"]) != null).ToDictionary(o => Txt(o["id"])!, o => o);
    }

    // ── a quién cobrar ──────────────────────────────────────────────────────
    public static async Task<JsonNode?> Morosos(McpCtx x, JsonObject a)
    {
        var saldos = await x.Get("/api/pagos/saldos") as JsonArray ?? [];
        var fichas = await Activos(x, false);
        var filas = new List<(int Dias, decimal Deuda, JsonObject Fila)>();
        foreach (var s in saldos.OfType<JsonObject>())
        {
            var vencida = Num(s["deuda_vencida"]);
            if (vencida <= 0.5m) continue;
            var ficha = fichas != null && fichas.TryGetValue(Txt(s["inquilino_id"]) ?? "", out var f) ? f : null;
            var dia = DiaDePago(ficha?["fecha_pago"]);
            int? dias = null;
            var per = Txt(s["periodo_vencido"]);
            if (per is { Length: 7 } && int.TryParse(per[..4], out var y) && int.TryParse(per[5..], out var m))
                dias = (x.Hoy - DiaEnMes(y, m, dia)).Days;
            filas.Add((dias ?? 0, vencida, new JsonObject
            {
                ["depto"] = s["depto_numero"]?.DeepClone(), ["nombre"] = s["nombre_completo"]?.DeepClone(),
                ["telefono"] = ficha?["tel_arrendatario"]?.DeepClone(),
                ["renta_vencida"] = vencida, ["renta_total_pendiente"] = Num(s["deuda_total"]),
                ["cuotas_extra_pendientes"] = Num(s["deuda_cuotas_extra"]),
                ["primer_mes_sin_pagar"] = per, ["dia_de_pago"] = dia, ["dias_desde_el_vencimiento"] = dias,
            }));
        }
        var orden = filas.OrderByDescending(f => f.Dias).ThenByDescending(f => f.Deuda).Select(f => f.Fila).ToList();
        return new JsonObject
        {
            ["fecha"] = x.Hoy.ToString("yyyy-MM-dd"), ["total_morosos"] = orden.Count, ["total_vencido"] = filas.Sum(f => f.Deuda),
            ["morosos"] = Arr(orden),
            ["nota"] = "dias_desde_el_vencimiento cuenta desde el día de pago pactado del primer mes sin pagar, sin sumar días de gracia. Ordenados del más atrasado al menos.",
        };
    }

    public static async Task<JsonNode?> ContratosPorVencer(McpCtx x, JsonObject a)
    {
        var dias = Entero(a, "dias", 60, 1, 365);
        var inq = await Activos(x, true) ?? [];
        var lista = inq.Values.Select(o => (O: o, T: Fecha(o["fecha_termino"]))).Where(t => t.T != null && (t.T.Value - x.Hoy).Days <= dias)
            .OrderBy(t => t.T).Select(t => new JsonObject
            {
                ["depto"] = t.O["depto_numero"]?.DeepClone(), ["nombre"] = t.O["nombre_completo"]?.DeepClone(), ["telefono"] = t.O["tel_arrendatario"]?.DeepClone(),
                ["fecha_termino"] = t.T!.Value.ToString("yyyy-MM-dd"), ["dias_restantes"] = (t.T.Value - x.Hoy).Days, ["renta"] = Num(t.O["renta"]),
            }).ToList();
        return new JsonObject { ["fecha"] = x.Hoy.ToString("yyyy-MM-dd"), ["ventana_dias"] = dias, ["total"] = lista.Count, ["contratos"] = Arr(lista), ["nota"] = "dias_restantes negativo = ya venció." };
    }

    public static async Task<JsonNode?> PagosDeLaSemana(McpCtx x, JsonObject a)
    {
        var dias = Entero(a, "dias", 7, 1, 31);
        var inq = await Activos(x, true) ?? [];
        var estados = await x.Get("/api/pagos/estados-actuales") as JsonArray ?? [];
        var abonado = estados.OfType<JsonObject>().Where(e => Txt(e["inquilino_id"]) != null).ToDictionary(e => Txt(e["inquilino_id"])!, e => Num(e["total_abonado"]));
        var lista = new List<(DateTime F, JsonObject Fila)>();
        foreach (var (id, o) in inq)
        {
            var dia = DiaDePago(o["fecha_pago"]); var renta = Num(o["renta"]);
            var fechas = new[] { DiaEnMes(x.Hoy.Year, x.Hoy.Month, dia), DiaEnMes(x.Hoy.AddMonths(1).Year, x.Hoy.AddMonths(1).Month, dia) };
            foreach (var f in fechas.Where(f => f >= x.Hoy && (f - x.Hoy).Days <= dias))
            {
                var pend = f.Month == x.Hoy.Month ? Math.Max(renta - abonado.GetValueOrDefault(id), 0) : renta;
                if (pend <= 0.5m) continue;
                lista.Add((f, new JsonObject
                {
                    ["depto"] = o["depto_numero"]?.DeepClone(), ["nombre"] = o["nombre_completo"]?.DeepClone(), ["telefono"] = o["tel_arrendatario"]?.DeepClone(),
                    ["fecha_de_pago"] = f.ToString("yyyy-MM-dd"), ["en_dias"] = (f - x.Hoy).Days, ["monto_pendiente"] = pend,
                }));
            }
        }
        var orden = lista.OrderBy(l => l.F).Select(l => l.Fila).ToList();
        return new JsonObject { ["desde"] = x.Hoy.ToString("yyyy-MM-dd"), ["dias"] = dias, ["total"] = orden.Count, ["por_pagar"] = Arr(orden), ["nota"] = "Solo quienes aún no cubren su renta y cuyo día de pago cae en la ventana. Los ya atrasados salen en 'morosos'." };
    }

    public static async Task<JsonNode?> ResumenDelMes(McpCtx x, JsonObject a)
    {
        var inq = await Activos(x, true) ?? [];
        var estados = await x.Get("/api/pagos/estados-actuales") as JsonArray ?? [];
        var abonado = estados.OfType<JsonObject>().Where(e => Txt(e["inquilino_id"]) != null).ToDictionary(e => Txt(e["inquilino_id"])!, e => Num(e["total_abonado"]));
        var deuda = await x.Get("/api/pagos/saldos/resumen") as JsonObject;
        var stats = await x.TryGet("/api/departamentos/stats") as JsonObject;

        decimal esperado = inq.Values.Sum(o => Num(o["renta"])), cobrado = 0;
        int completos = 0, parciales = 0, sinPago = 0;
        foreach (var (id, o) in inq)
        {
            var ab = abonado.GetValueOrDefault(id); var renta = Num(o["renta"]);
            cobrado += Math.Min(ab, renta);
            if (ab >= renta - 0.5m) completos++; else if (ab > 0) parciales++; else sinPago++;
        }
        var r = new JsonObject
        {
            ["mes"] = $"{Meses[x.Hoy.Month - 1]} {x.Hoy.Year}", ["inquilinos_activos"] = inq.Count,
            ["renta_esperada_del_mes"] = esperado, ["cobrado_del_mes"] = cobrado, ["pendiente_del_mes"] = Math.Max(esperado - cobrado, 0),
            ["porcentaje_cobrado"] = esperado > 0 ? Math.Round(cobrado / esperado * 100, 1) : 0,
            ["pagaron_completo"] = completos, ["pagaron_parcial"] = parciales, ["sin_pago"] = sinPago,
            ["deuda_vencida_total"] = Num(deuda?["total_general"]), ["total_por_cobrar"] = Num(deuda?["total_por_cobrar"]),
        };
        if (stats != null)
        {
            r["departamentos_total"] = stats["total"]?.DeepClone(); r["departamentos_ocupados"] = stats["ocupados"]?.DeepClone();
            r["departamentos_disponibles"] = stats["disponibles"]?.DeepClone(); r["contratos_por_vencer_30_dias"] = stats["contratos_por_vencer"]?.DeepClone();
            r["contratos_vencidos"] = stats["contratos_vencidos"]?.DeepClone();
        }
        return r;
    }

    // ── para el inquilino (y el admin por depto) ────────────────────────────
    public static async Task<JsonNode?> DatosParaPagar(McpCtx x, JsonObject a)
    {
        JsonObject? cfg; JsonObject? ficha = null; decimal? deuda = null;
        if (x.Rol == "inquilino")
        {
            ficha = await x.Get("/api/inquilinos/mi-depto") as JsonObject ?? throw new AppError("No tienes un departamento activo.", 404);
            cfg = await x.Get("/api/config") as JsonObject;
            if (Txt(ficha["id"]) is { } id && await x.TryGet($"/api/pagos/saldo/{id}") is JsonObject s) deuda = Num(s["deuda_total"]);
        }
        else
        {
            // La CLABE es dato de cobranza: un colaborador necesita pagos, pagos.marcar o cuentas (el admin siempre).
            if (x.Rol != "admin")
            {
                var yo = await x.Get("/api/auth/me") as JsonObject;
                var permisos = (yo?["permisos"] as JsonArray)?.Select(Txt).ToHashSet() ?? [];
                if (!permisos.Overlaps(["pagos", "pagos.marcar", "cuentas"]))
                    throw new AppError("Sin permiso: necesitas el permiso de pagos o cuentas para ver los datos de pago.", 403);
            }
            var depto = Entero(a, "depto", 0, 0, 100000);
            if (depto == 0) throw new AppError("Indica el número de departamento (parámetro 'depto').", 400);
            cfg = await x.Get($"/api/config?depto_numero={depto}") as JsonObject;
            ficha = (await Activos(x, false))?.Values.FirstOrDefault(o => Txt(o["depto_numero"]) == depto.ToString());
        }
        var clabe = Txt(cfg?["banco_clabe"]);
        var metodo = Txt(ficha?["metodo_pago"]);
        var r = new JsonObject
        {
            ["depto"] = ficha?["depto_numero"]?.DeepClone(), ["renta_mensual"] = Num(ficha?["renta"]), ["dia_de_pago"] = ficha is null ? null : DiaDePago(ficha["fecha_pago"]),
            ["metodo_de_pago_pactado"] = metodo, ["adeudo_total"] = deuda,
            ["transferencia"] = string.IsNullOrEmpty(clabe) ? null : new JsonObject { ["banco"] = cfg?["banco_nombre"]?.DeepClone(), ["clabe"] = clabe, ["titular"] = cfg?["banco_titular"]?.DeepClone(), ["concepto_sugerido"] = $"Renta depto {Txt(ficha?["depto_numero"])} {Meses[x.Hoy.Month - 1]} {x.Hoy.Year}" },
        };
        if (string.IsNullOrEmpty(clabe)) r["nota"] = "Este departamento no tiene una cuenta bancaria asignada; el pago es en efectivo o se debe confirmar con el administrador.";
        return r;
    }

    // ── bitácora de consultas del MCP (solo admin) ──────────────────────────
    public static async Task<JsonNode?> Bitacora(McpCtx x, JsonObject a)
    {
        if (x.Rol != "admin") throw new AppError("Solo el administrador puede ver la bitácora.", 403);
        var n = Entero(a, "limite", 50, 1, 200);
        var rs = await Db.Query(
            @"SELECT a.created_at, u.nombre_completo, u.email, u.rol, a.datos_nuevos, a.ip_address
              FROM auditoria a JOIN usuarios u ON u.id = a.usuario_id
              WHERE a.tabla_afectada = 'mcp' AND (u.id = $1 OR u.admin_id = $1)
              ORDER BY a.created_at DESC LIMIT $2", x.UserId, n);
        var filas = rs.Rows.Select(r => new JsonObject
        {
            ["cuando"] = r.Dt("created_at")?.ToString("yyyy-MM-dd HH:mm:ss 'UTC'"), ["quien"] = r.S("nombre_completo"), ["correo"] = r.S("email"), ["rol"] = r.S("rol"),
            ["herramienta"] = r.J("datos_nuevos")?["herramienta"]?.DeepClone(), ["parametros"] = r.J("datos_nuevos")?["parametros"]?.DeepClone(),
            ["resultado"] = r.J("datos_nuevos")?["ok"]?.GetValue<bool>() == true ? "ok" : "error", ["ip"] = r.S("ip_address"),
        }).ToList();
        return new JsonObject { ["total"] = filas.Count, ["consultas"] = Arr(filas) };
    }

    // ── gráficas ────────────────────────────────────────────────────────────
    public static async Task<JsonNode?> GraficaIngresos(McpCtx x, JsonObject a)
    {
        var year = Entero(a, "year", x.Hoy.Year, 2000, 2100);
        var m = await x.Get($"/api/reportes/mensual?year={year}") as JsonObject;
        var meses = (m?["meses"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        var valores = Enumerable.Range(1, 12).Select(i => (double)Num(meses.FirstOrDefault(o => Num(o["mes"]) == i)?["total"])).ToArray();
        return Grafica(x, $"Ingresos cobrados por mes — {year}", Meses, valores);
    }

    public static async Task<JsonNode?> GraficaDeuda(McpCtx x, JsonObject a)
    {
        var saldos = (await x.Get("/api/pagos/saldos") as JsonArray ?? []).OfType<JsonObject>()
            .Select(s => (Dep: Txt(s["depto_numero"]), V: (double)Num(s["deuda_total"]))).Where(s => s.V > 0.5).OrderByDescending(s => s.V).Take(30).ToList();
        if (saldos.Count == 0) return new JsonObject { ["mensaje"] = "Nadie tiene saldo pendiente: no hay nada que graficar." };
        return Grafica(x, "Saldo pendiente por departamento", saldos.Select(s => $"Depto {s.Dep}").ToArray(), saldos.Select(s => s.V).ToArray());
    }

    static JsonObject Grafica(McpCtx x, string titulo, string[] etiquetas, double[] valores)
    {
        var token = Jwt.Create(new JsonObject
        {
            ["scope"] = "mcp_chart", ["t"] = titulo,
            ["l"] = new JsonArray(etiquetas.Select(e => (JsonNode)e).ToArray()), ["v"] = new JsonArray(valores.Select(v => (JsonNode)v).ToArray()),
        }, "2h");
        return new JsonObject
        {
            ["titulo"] = titulo,
            ["datos"] = Arr(etiquetas.Select((e, i) => new JsonObject { ["etiqueta"] = e, ["valor"] = valores[i] })),
            ["total"] = valores.Sum(),
            ["grafica_url"] = $"{x.Emisor}/mcp/grafica?t={Uri.EscapeDataString(token)}",
            ["nota"] = "grafica_url es una imagen SVG de barras (válida 2 horas): muéstrala como enlace o imagen. Si tu cliente no la muestra, grafica tú mismo 'datos'.",
        };
    }
}
