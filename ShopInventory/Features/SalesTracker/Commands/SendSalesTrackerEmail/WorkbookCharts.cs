using System.Globalization;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using S = DocumentFormat.OpenXml.Spreadsheet;

namespace ShopInventory.Features.SalesTracker.Commands.SendSalesTrackerEmail;

internal enum WorkbookChartKind
{
    /// <summary>Upright bars side by side.</summary>
    Column,

    /// <summary>Upright bars stacked on each other.</summary>
    StackedColumn,

    /// <summary>Bars across, the first category at the top.</summary>
    Bar,

    Line
}

/// <summary>Where a chart sits: the cells its corners are in, counted from 0, the bottom-right one just past it.</summary>
internal sealed record WorkbookChartAnchor(int FromColumn, int FromRow, int ToColumn, int ToRow);

/// <summary>One series: the cells it is read from, and their values, which a reader shows until it recalculates.</summary>
/// <param name="Name">The series' name, as the legend shows it.</param>
/// <param name="NameRef">The cell holding the name, as a sheet reference.</param>
/// <param name="ValuesRef">The cells holding the values, as a sheet reference.</param>
/// <param name="Values">The values, one per category; null for a gap.</param>
/// <param name="Color">Its colour, as six hex digits.</param>
/// <param name="Dashed">A line drawn dashed.</param>
/// <param name="PointColors">A colour per bar, when the bars differ.</param>
/// <param name="Marks">A line drawn as a short mark over each category and nothing between, as a day's target over its bar.</param>
internal sealed record WorkbookChartSeries(
    string Name, string NameRef, string ValuesRef, IReadOnlyList<decimal?> Values, string Color,
    bool Dashed = false, IReadOnlyList<string>? PointColors = null, bool Marks = false);

/// <summary>A chart: its bars or line, any line drawn over the bars, and how its numbers read.</summary>
/// <param name="Title">The heading over the chart.</param>
/// <param name="Kind">How <paramref name="Series"/> are drawn.</param>
/// <param name="CategoriesRef">The cells holding the categories, as a sheet reference.</param>
/// <param name="Categories">The categories' names, as the cells hold them.</param>
/// <param name="Series">The chart's own series, drawn as <paramref name="Kind"/>.</param>
/// <param name="Lines">Lines over the bars on the same axes, such as a target.</param>
/// <param name="AxisFormat">The value axis's number format.</param>
/// <param name="LabelFormat">A label at the end of each bar in this format; none when null. A labelled chart needs no value axis, so it has none.</param>
/// <param name="Legend">Whether the series are named over the chart.</param>
/// <param name="Anchor">Where the chart sits on its sheet.</param>
internal sealed record WorkbookChart(
    string Title,
    WorkbookChartKind Kind,
    string CategoriesRef,
    IReadOnlyList<string> Categories,
    IReadOnlyList<WorkbookChartSeries> Series,
    IReadOnlyList<WorkbookChartSeries> Lines,
    string AxisFormat,
    string? LabelFormat,
    bool Legend,
    WorkbookChartAnchor Anchor);

/// <summary>How the charts' text and rules look: the workbook's font and the email's greys.</summary>
internal sealed record WorkbookChartStyle(string Font, string Ink, string Muted, string Rule, string StrongRule);

/// <summary>
/// Adds Excel's own charts to a sheet of a saved workbook. ClosedXML draws none, so they are written into
/// the file with the OpenXML SDK once ClosedXML has saved it.
/// </summary>
/// <remarks>
/// A chart reads its figures from cells, as one made in Excel does, and carries them too, so a reader that
/// does not recalculate — a phone's preview, Outlook's — draws it the same. The cells may be in hidden
/// columns: every chart plots hidden cells.
/// </remarks>
internal static class WorkbookCharts
{
    private static readonly XNamespace C = "http://schemas.openxmlformats.org/drawingml/2006/chart";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Xdr = "http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing";

    private const int CategoryAxisId = 48650112;
    private const int ValueAxisId = 48651648;

    public static byte[] Add(byte[] workbook, string sheetName, IReadOnlyList<WorkbookChart> charts, WorkbookChartStyle style)
    {
        if (charts.Count == 0)
        {
            return workbook;
        }

        using var stream = new MemoryStream();
        stream.Write(workbook);
        using (var document = SpreadsheetDocument.Open(stream, isEditable: true))
        {
            var workbookPart = document.WorkbookPart!;
            var sheet = workbookPart.Workbook.Sheets!.Elements<S.Sheet>().Single(candidate => candidate.Name?.Value == sheetName);
            var worksheetPart = (WorksheetPart)workbookPart.GetPartById(sheet.Id!.Value!);
            var drawingsPart = worksheetPart.AddNewPart<DrawingsPart>();

            var anchors = new List<XElement>();
            for (var index = 0; index < charts.Count; index++)
            {
                var chartPart = drawingsPart.AddNewPart<ChartPart>();
                using (var chartStream = chartPart.GetStream(FileMode.Create, FileAccess.Write))
                {
                    Chart(charts[index], style).Save(chartStream);
                }

                anchors.Add(Anchor(charts[index], index + 2, drawingsPart.GetIdOfPart(chartPart)));
            }

            using (var drawingStream = drawingsPart.GetStream(FileMode.Create, FileAccess.Write))
            {
                new XDocument(new XElement(Xdr + "wsDr",
                    new XAttribute(XNamespace.Xmlns + "xdr", Xdr),
                    new XAttribute(XNamespace.Xmlns + "a", A),
                    anchors)).Save(drawingStream);
            }

            // The sheet points at its drawing, in the place the schema keeps for it.
            var worksheet = worksheetPart.Worksheet;
            var drawing = new S.Drawing { Id = worksheetPart.GetIdOfPart(drawingsPart) };
            var after = worksheet.ChildElements.FirstOrDefault(element => element is S.LegacyDrawing or S.LegacyDrawingHeaderFooter
                or S.Picture or S.OleObjects or S.Controls or S.WebPublishItems or S.TableParts or S.WorksheetExtensionList);
            if (after is null)
            {
                worksheet.AppendChild(drawing);
            }
            else
            {
                worksheet.InsertBefore(drawing, after);
            }

            worksheet.Save();
        }

        return stream.ToArray();
    }

    // ── The drawing ──────────────────────────────────────────────────────────────────────────

    private static XElement Anchor(WorkbookChart chart, int id, string relationship) =>
        new(Xdr + "twoCellAnchor", new XAttribute("editAs", "oneCell"),
            Corner("from", chart.Anchor.FromColumn, chart.Anchor.FromRow),
            Corner("to", chart.Anchor.ToColumn, chart.Anchor.ToRow),
            new XElement(Xdr + "graphicFrame", new XAttribute("macro", string.Empty),
                new XElement(Xdr + "nvGraphicFramePr",
                    new XElement(Xdr + "cNvPr", new XAttribute("id", id), new XAttribute("name", $"Chart {id - 1}"), new XAttribute("descr", chart.Title)),
                    new XElement(Xdr + "cNvGraphicFramePr")),
                new XElement(Xdr + "xfrm",
                    new XElement(A + "off", new XAttribute("x", 0), new XAttribute("y", 0)),
                    new XElement(A + "ext", new XAttribute("cx", 0), new XAttribute("cy", 0))),
                new XElement(A + "graphic",
                    new XElement(A + "graphicData", new XAttribute("uri", C.NamespaceName),
                        new XElement(C + "chart",
                            new XAttribute(XNamespace.Xmlns + "c", C),
                            new XAttribute(XNamespace.Xmlns + "r", R),
                            new XAttribute(R + "id", relationship))))),
            new XElement(Xdr + "clientData"));

    private static XElement Corner(string name, int column, int row) =>
        new(Xdr + name,
            new XElement(Xdr + "col", column),
            new XElement(Xdr + "colOff", 0),
            new XElement(Xdr + "row", row),
            new XElement(Xdr + "rowOff", 0));

    // ── The chart ────────────────────────────────────────────────────────────────────────────

    private static XDocument Chart(WorkbookChart chart, WorkbookChartStyle style)
    {
        var across = chart.Kind == WorkbookChartKind.Bar;
        var plots = new List<XElement>();
        if (chart.Series.Count > 0)
        {
            plots.Add(chart.Kind == WorkbookChartKind.Line
                ? LinePlot(chart, chart.Series, 0, style)
                : BarPlot(chart, style));
        }

        if (chart.Lines.Count > 0)
        {
            plots.Add(LinePlot(chart, chart.Lines, chart.Series.Count, style));
        }

        return new XDocument(
            new XElement(C + "chartSpace",
                new XAttribute(XNamespace.Xmlns + "c", C),
                new XAttribute(XNamespace.Xmlns + "a", A),
                new XAttribute(XNamespace.Xmlns + "r", R),
                Val("date1904", 0),
                Val("lang", "en-US"),
                Val("roundedCorners", 0),
                new XElement(C + "chart",
                    Title(chart.Title, style),
                    Val("autoTitleDeleted", 0),
                    new XElement(C + "plotArea",
                        new XElement(C + "layout"),
                        plots,
                        CategoryAxis(across, style),
                        ValueAxis(chart, across, style),
                        new XElement(C + "spPr", new XElement(A + "noFill"), new XElement(A + "ln", new XElement(A + "noFill")))),
                    chart.Legend
                        ? new XElement(C + "legend", Val("legendPos", "t"), Val("overlay", 0), Text(800, style.Muted, style))
                        : null,
                    Val("plotVisOnly", 0),
                    Val("dispBlanksAs", "gap")),
                new XElement(C + "spPr",
                    Fill("FFFFFF"),
                    new XElement(A + "ln", new XAttribute("w", 9525), Fill(style.Rule))),
                Text(800, style.Muted, style)));
    }

    private static XElement BarPlot(WorkbookChart chart, WorkbookChartStyle style)
    {
        var stacked = chart.Kind == WorkbookChartKind.StackedColumn;
        return new XElement(C + "barChart",
            Val("barDir", chart.Kind == WorkbookChartKind.Bar ? "bar" : "col"),
            Val("grouping", stacked ? "stacked" : "clustered"),
            Val("varyColors", 0),
            chart.Series.Select((series, index) => new XElement(C + "ser",
                Val("idx", index),
                Val("order", index),
                SeriesName(series),
                new XElement(C + "spPr", Fill(series.Color)),
                Val("invertIfNegative", 0),
                (series.PointColors ?? []).Select((color, point) => new XElement(C + "dPt",
                    Val("idx", point),
                    Val("invertIfNegative", 0),
                    Val("bubble3D", 0),
                    new XElement(C + "spPr", Fill(color)))),
                chart.LabelFormat is { } format ? Labels(format, stacked ? null : "outEnd", style) : null,
                Categories(chart),
                Values(series, chart.Categories.Count))),
            Val("gapWidth", chart.Kind == WorkbookChartKind.Bar ? 45 : 60),
            Val("overlap", stacked ? 100 : -5),
            Val("axId", CategoryAxisId),
            Val("axId", ValueAxisId));
    }

    private static XElement LinePlot(WorkbookChart chart, IReadOnlyList<WorkbookChartSeries> lines, int first, WorkbookChartStyle style) =>
        new(C + "lineChart",
            Val("grouping", "standard"),
            Val("varyColors", 0),
            lines.Select((series, index) => new XElement(C + "ser",
                Val("idx", first + index),
                Val("order", first + index),
                SeriesName(series),
                series.Marks
                    ? new XElement(C + "spPr", new XElement(A + "ln", new XElement(A + "noFill")))
                    : new XElement(C + "spPr",
                        new XElement(A + "ln", new XAttribute("w", series.Dashed ? 19050 : 28575), new XAttribute("cap", "rnd"),
                            Fill(series.Color),
                            series.Dashed ? new XElement(A + "prstDash", new XAttribute("val", "dash")) : null,
                            new XElement(A + "round"))),
                series.Marks
                    ? new XElement(C + "marker",
                        Val("symbol", "dash"),
                        // About half a category wide: wide over a few days, narrow over a month.
                        Val("size", Math.Clamp(240 / Math.Max(1, chart.Categories.Count), 5, 24)),
                        new XElement(C + "spPr", Fill(series.Color), new XElement(A + "ln", new XAttribute("w", 9525), Fill(series.Color))))
                    : new XElement(C + "marker", Val("symbol", "none")),
                Categories(chart),
                Values(series, chart.Categories.Count),
                Val("smooth", 0))),
            Val("marker", 1),
            Val("axId", CategoryAxisId),
            Val("axId", ValueAxisId));

    private static XElement CategoryAxis(bool across, WorkbookChartStyle style) =>
        new(C + "catAx",
            Val("axId", CategoryAxisId),
            new XElement(C + "scaling", Val("orientation", across ? "maxMin" : "minMax")),
            Val("delete", 0),
            Val("axPos", across ? "l" : "b"),
            Val("majorTickMark", "none"),
            Val("minorTickMark", "none"),
            Val("tickLblPos", "nextTo"),
            new XElement(C + "spPr", new XElement(A + "ln", new XAttribute("w", 9525), Fill(style.StrongRule))),
            Text(800, style.Muted, style),
            Val("crossAx", ValueAxisId),
            Val("crosses", "autoZero"),
            Val("auto", 1),
            Val("lblAlgn", "ctr"),
            Val("lblOffset", 100),
            Val("noMultiLvlLbl", 0));

    private static XElement ValueAxis(WorkbookChart chart, bool across, WorkbookChartStyle style) =>
        new(C + "valAx",
            Val("axId", ValueAxisId),
            new XElement(C + "scaling", Val("orientation", "minMax")),
            Val("delete", chart.LabelFormat is null ? 0 : 1),
            Val("axPos", across ? "b" : "l"),
            chart.LabelFormat is null
                ? new XElement(C + "majorGridlines",
                    new XElement(C + "spPr", new XElement(A + "ln", new XAttribute("w", 9525), Fill(style.Rule))))
                : null,
            new XElement(C + "numFmt", new XAttribute("formatCode", chart.AxisFormat), new XAttribute("sourceLinked", 0)),
            Val("majorTickMark", "none"),
            Val("minorTickMark", "none"),
            Val("tickLblPos", "nextTo"),
            new XElement(C + "spPr", new XElement(A + "ln", new XElement(A + "noFill"))),
            Text(800, style.Muted, style),
            Val("crossAx", CategoryAxisId),
            // Bars across read top down, so the value axis crosses at the last category to stay at the foot.
            Val("crosses", across ? "max" : "autoZero"),
            Val("crossBetween", "between"));

    private static XElement Labels(string format, string? position, WorkbookChartStyle style) =>
        new(C + "dLbls",
            new XElement(C + "numFmt", new XAttribute("formatCode", format), new XAttribute("sourceLinked", 0)),
            new XElement(C + "spPr", new XElement(A + "noFill"), new XElement(A + "ln", new XElement(A + "noFill"))),
            Text(800, style.Ink, style),
            position is null ? null : Val("dLblPos", position),
            Val("showLegendKey", 0),
            Val("showVal", 1),
            Val("showCatName", 0),
            Val("showSerName", 0),
            Val("showPercent", 0),
            Val("showBubbleSize", 0));

    private static XElement SeriesName(WorkbookChartSeries series) =>
        new(C + "tx",
            new XElement(C + "strRef",
                new XElement(C + "f", series.NameRef),
                new XElement(C + "strCache",
                    Val("ptCount", 1),
                    new XElement(C + "pt", new XAttribute("idx", 0), new XElement(C + "v", series.Name)))));

    private static XElement Categories(WorkbookChart chart) =>
        new(C + "cat",
            new XElement(C + "strRef",
                new XElement(C + "f", chart.CategoriesRef),
                new XElement(C + "strCache",
                    Val("ptCount", chart.Categories.Count),
                    chart.Categories.Select((category, index) =>
                        new XElement(C + "pt", new XAttribute("idx", index), new XElement(C + "v", category))))));

    private static XElement Values(WorkbookChartSeries series, int count) =>
        new(C + "val",
            new XElement(C + "numRef",
                new XElement(C + "f", series.ValuesRef),
                new XElement(C + "numCache",
                    new XElement(C + "formatCode", "General"),
                    Val("ptCount", count),
                    series.Values
                        .Select((value, index) => (value, index))
                        .Where(point => point.value is not null)
                        .Select(point => new XElement(C + "pt", new XAttribute("idx", point.index),
                            new XElement(C + "v", point.value!.Value.ToString(CultureInfo.InvariantCulture)))))));

    private static XElement Title(string title, WorkbookChartStyle style) =>
        new(C + "title",
            new XElement(C + "tx",
                new XElement(C + "rich",
                    new XElement(A + "bodyPr"),
                    new XElement(A + "lstStyle"),
                    new XElement(A + "p",
                        new XElement(A + "pPr", RunProperties("defRPr", 1100, style.Ink, style, bold: true)),
                        new XElement(A + "r",
                            RunProperties("rPr", 1100, style.Ink, style, bold: true),
                            new XElement(A + "t", title))))),
            Val("overlay", 0));

    /// <summary>The font, size and colour of a chart's, an axis's or a legend's text.</summary>
    private static XElement Text(int size, string color, WorkbookChartStyle style) =>
        new(C + "txPr",
            new XElement(A + "bodyPr"),
            new XElement(A + "lstStyle"),
            new XElement(A + "p",
                new XElement(A + "pPr", RunProperties("defRPr", size, color, style, bold: false)),
                new XElement(A + "endParaRPr", new XAttribute("lang", "en-US"))));

    private static XElement RunProperties(string name, int size, string color, WorkbookChartStyle style, bool bold) =>
        new(A + name,
            name == "rPr" ? new XAttribute("lang", "en-US") : null,
            new XAttribute("sz", size),
            new XAttribute("b", bold ? 1 : 0),
            Fill(color),
            new XElement(A + "latin", new XAttribute("typeface", style.Font)));

    private static XElement Fill(string color) =>
        new(A + "solidFill", new XElement(A + "srgbClr", new XAttribute("val", color)));

    private static XElement Val(string name, object value) =>
        new(C + name, new XAttribute("val", value));
}
