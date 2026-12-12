using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace VertexRent.Api;

/// <summary>
/// Gráficas de barras como SVG. La URL lleva los datos dentro de un token firmado que vence en 2 horas: no requiere sesión
/// (el asistente la abre sin credenciales), no consulta la base y no se puede alterar para ver datos que no se pidieron.
/// </summary>
internal static class McpGraficas
{
    public static void Map(WebApplication app) =>
        app.MapGet("/mcp/grafica", (HttpContext c) => Servir(c.Request.Query["t"].ToString())).Limit(RateLimits.Token, "mcp-grafica");

    static IResult Servir(string token)
    {
        var p = Jwt.Verify(string.IsNullOrEmpty(token) ? null : token);
        if (p == null || Js.Str(p["scope"]) != "mcp_chart" || p["l"] is not JsonArray l || p["v"] is not JsonArray v || l.Count != v.Count || l.Count is 0 or > 40)
            return Results.Text("Enlace inválido o vencido.", "text/plain; charset=utf-8", Encoding.UTF8, 404);
        var etiquetas = l.Select(x => Js.Str(x) ?? "").ToArray();
        var valores = v.Select(x => x is JsonValue jv && double.TryParse(jv.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? d : 0).ToArray();
        return new Svg(Dibujar(Js.Str(p["t"]) ?? "Gráfica", etiquetas, valores));
    }

    sealed class Svg(string cuerpo) : IResult
    {
        public async Task ExecuteAsync(HttpContext c)
        {
            c.Response.ContentType = "image/svg+xml; charset=utf-8";
            c.Response.Headers["Cache-Control"] = "private, max-age=300";
            c.Response.Headers["X-Content-Type-Options"] = "nosniff";
            // Es una imagen estática: ningún script ni recurso externo.
            c.Response.Headers["Content-Security-Policy"] = "default-src 'none'; style-src 'unsafe-inline'; img-src data:";
            await c.Response.WriteAsync(cuerpo);
        }
    }

    static string Dinero(double v) => "$" + Math.Round(v).ToString("#,##0", CultureInfo.InvariantCulture);
    static string E(string s) => WebUtility.HtmlEncode(s);

    static double PasoBonito(double x)
    {
        var p = Math.Pow(10, Math.Floor(Math.Log10(x))); var f = x / p;
        return (f <= 1 ? 1 : f <= 2 ? 2 : f <= 5 ? 5 : 10) * p;
    }

    internal static string Dibujar(string titulo, string[] et, double[] val)
    {
        const int W = 900, H = 480, ML = 84, MR = 24, MT = 64, MB = 96;
        double max = Math.Max(val.Max(), 1), paso = PasoBonito(max / 5), top = Math.Ceiling(max / paso) * paso;
        double pw = W - ML - MR, ph = H - MT - MB, banda = pw / val.Length, ancho = banda * 0.62;
        var inv = CultureInfo.InvariantCulture;
        string F(double d) => d.ToString("0.##", inv);
        var sb = new StringBuilder();
        sb.Append($"<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 {W} {H}' width='{W}' height='{H}' font-family='system-ui,-apple-system,Segoe UI,sans-serif'>");
        sb.Append($"<rect width='{W}' height='{H}' fill='#ffffff'/><text x='{ML}' y='36' font-size='20' font-weight='700' fill='#111827'>{E(titulo)}</text>");
        for (var g = 0; g * paso <= top + 1e-9; g++)
        {
            var y = MT + ph - g * paso / top * ph;
            sb.Append($"<line x1='{ML}' y1='{F(y)}' x2='{W - MR}' y2='{F(y)}' stroke='#e5e7eb'/><text x='{ML - 8}' y='{F(y + 4)}' font-size='12' text-anchor='end' fill='#6b7280'>{Dinero(g * paso)}</text>");
        }
        var chico = val.Length > 12; var rotar = val.Length > 8 || et.Any(e => e.Length > 8);
        for (var i = 0; i < val.Length; i++)
        {
            var h = val[i] / top * ph; var x = ML + i * banda + (banda - ancho) / 2; var y = MT + ph - h; var cx = x + ancho / 2;
            sb.Append($"<rect x='{F(x)}' y='{F(y)}' width='{F(ancho)}' height='{F(Math.Max(h, 0))}' rx='3' fill='#3b82f6'/>");
            if (val[i] > 0) sb.Append($"<text x='{F(cx)}' y='{F(y - 6)}' font-size='{(chico ? 10 : 12)}' text-anchor='middle' fill='#111827'>{Dinero(val[i])}</text>");
            var ly = MT + ph + 18;
            sb.Append(rotar
                ? $"<text transform='translate({F(cx)},{ly}) rotate(-35)' font-size='12' text-anchor='end' fill='#374151'>{E(et[i])}</text>"
                : $"<text x='{F(cx)}' y='{ly}' font-size='12' text-anchor='middle' fill='#374151'>{E(et[i])}</text>");
        }
        sb.Append($"<text x='{W - MR}' y='{H - 10}' font-size='11' text-anchor='end' fill='#9ca3af'>NethRent</text></svg>");
        return sb.ToString();
    }
}
