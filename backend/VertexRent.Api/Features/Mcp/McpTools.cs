namespace VertexRent.Api;

/// <summary>Parámetro de una herramienta MCP. Kind: string | integer | uuid.</summary>
internal sealed record McpParam(string Name, string Kind, string Desc, bool Required = false, bool InPath = false);

/// <summary>
/// Herramienta MCP de SOLO LECTURA: cada una es un GET a una ruta existente de la API. Los permisos y el aislamiento por
/// propietario los aplica la propia API con la sesión de quien pregunta; aquí no se duplica ninguna regla.
/// Para = quién la ve en tools/list: "staff" (admin/cobrador), "inquilino" o "todos".
/// </summary>
internal sealed record McpTool(string Name, string Desc, string Path, string Para, params McpParam[] Params);

internal static class McpCatalogo
{
    static McpParam Id(string desc = "Id (uuid) del inquilino. Obténlo con listar_inquilinos.") => new("id", "uuid", desc, true, true);
    static McpParam Anio => new("year", "integer", "Año, p. ej. 2026. Si se omite, el año actual.");

    public static readonly McpTool[] Todas =
    [
        new("mi_perfil", "Datos de la sesión: nombre, correo, rol y permisos de quien pregunta.", "/api/auth/me", "todos"),

        // ── Administrador / colaborador ──────────────────────────────────────
        new("listar_inquilinos", "Lista inquilinos con su departamento, renta y estado. Filtra por nombre/teléfono (search), estado o número de departamento.",
            "/api/inquilinos", "staff",
            new("search", "string", "Texto a buscar en el nombre."), new("estado", "string", "activo, inactivo o vencido."), new("depto", "string", "Número de departamento.")),
        new("detalle_inquilino", "Ficha completa de un inquilino: contrato, renta, depósito, fiador, contacto e historial de cambios.", "/api/inquilinos/{id}", "staff", Id()),
        new("listar_departamentos", "Lista de departamentos con su estado (ocupado/disponible) y cuenta bancaria asignada.", "/api/departamentos", "staff"),
        new("detalle_departamento", "Un departamento por número, con su inquilino actual.", "/api/departamentos/{numero}", "staff",
            new McpParam("numero", "integer", "Número del departamento.", true, true)),
        new("estadisticas_departamentos", "Totales: cuántos departamentos hay, ocupados y disponibles.", "/api/departamentos/stats", "staff"),
        new("estado_de_pagos_del_mes", "Por inquilino: si la renta del mes en curso está pagada, parcial, pendiente o con comprobante por revisar.", "/api/pagos/estados-actuales", "staff"),
        new("resumen_de_deuda", "Deuda total y cuántos inquilinos tienen saldo pendiente.", "/api/pagos/saldos/resumen", "staff"),
        new("saldos_por_inquilino", "Saldo pendiente de cada inquilino (renta de meses anteriores y actual).", "/api/pagos/saldos", "staff"),
        new("comprobantes_pendientes", "Comprobantes de transferencia subidos por inquilinos que falta revisar.", "/api/pagos/comprobantes-pendientes", "staff"),
        new("reporte_mensual", "Cobrado y esperado por mes de un año.", "/api/reportes/mensual", "staff", Anio),
        new("reporte_anual", "Resumen anual de ingresos.", "/api/reportes/anual", "staff", Anio),
        new("listar_cuentas_bancarias", "Cuentas bancarias registradas para recibir transferencias.", "/api/cuentas-bancarias", "staff"),
        new("listar_cuotas_extra", "Cuotas extra (cargos adicionales a la renta). Solo administrador.", "/api/cuotas", "staff",
            new("inquilino_id", "uuid", "Filtra por inquilino."), new("estado", "string", "Estado de la cuota.")),
        new("resumen_de_contratos", "Cuántos contratos hay generados y cuáles están por vencer.", "/api/contratos/resumen", "staff"),

        // ── Inquilino ────────────────────────────────────────────────────────
        new("mi_departamento", "Mi departamento, contrato, renta y fecha de pago. Incluye mi id de inquilino para las demás consultas.", "/api/inquilinos/mi-depto", "inquilino"),

        // ── Todos (la API valida que el inquilino consulte solo lo suyo) ─────
        new("estado_de_pago_actual", "Renta del mes en curso de un inquilino: abonado, saldo y si está atrasado.", "/api/pagos/estado/{id}", "todos", Id()),
        new("saldo_de_renta", "Deuda de renta de un inquilino, mes por mes.", "/api/pagos/saldo/{id}", "todos", Id()),
        new("historial_de_pagos", "Pagos de renta registrados de un inquilino.", "/api/pagos/historial/{id}", "todos", Id()),
        new("saldo_de_deposito", "Cuánto lleva abonado del depósito y cuánto falta.", "/api/depositos/{id}/saldo", "todos", Id()),
        new("abonos_de_deposito", "Abonos al depósito de un inquilino.", "/api/depositos/{id}/abonos", "todos", Id()),
        new("listar_tickets", "Tickets de mantenimiento o reportes. Un inquilino ve solo los suyos.", "/api/tickets", "todos",
            new("estado", "string", "Estado del ticket."), new("mes", "string", "Mes en formato AAAA-MM.")),
        new("listar_notificaciones", "Notificaciones recientes de la cuenta.", "/api/notificaciones", "todos"),
    ];

    public static McpTool? Buscar(string name) => Todas.FirstOrDefault(t => t.Name == name);

    /// <summary>Un inquilino solo ve herramientas "todos" e "inquilino"; admin y cobrador, "staff" y "todos".</summary>
    public static bool Visible(McpTool t, string rol) =>
        t.Para == "todos" || (t.Para == "inquilino" ? rol == "inquilino" : rol is "admin" or "cobrador");
}
