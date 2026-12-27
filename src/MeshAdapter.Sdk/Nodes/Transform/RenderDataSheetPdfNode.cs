using Meshmakers.Common.Shared;
using System.Globalization;
using System.Text.Json.Nodes;
using Meshmakers.Octo.MeshAdapter.Nodes.Transform;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace Meshmakers.Octo.Sdk.MeshAdapter.Nodes.Transform;

/// <summary>
/// Renders a structured data sheet (title, subtitle, labelled sections and an
/// optional footer note) into a single base64-encoded PDF using QuestPDF. The
/// node is domain-agnostic: the accounting cover-sheet content is assembled by
/// the pipeline into the model this node consumes. See
/// <see cref="RenderDataSheetPdfNodeConfiguration"/> for the model shape.
/// </summary>
[NodeConfiguration(typeof(RenderDataSheetPdfNodeConfiguration))]
// ReSharper disable once ClassNeverInstantiated.Global
public class RenderDataSheetPdfNode(NodeDelegate next) : IPipelineNode
{
    static RenderDataSheetPdfNode()
    {
        // meshmakers GmbH qualifies for the free QuestPDF Community license.
        QuestPDF.Settings.License = LicenseType.Community;
    }

    /// <inheritdoc />
    public async Task ProcessObjectAsync(IDataContext dataContext, INodeContext nodeContext)
    {
        var config = nodeContext.GetNodeConfiguration<RenderDataSheetPdfNodeConfiguration>();

        if (dataContext.Get<JsonNode>(config.Path) is not JsonObject model)
        {
            throw MeshAdapterPipelineExecutionException.DataSheetModelInvalid(nodeContext, config.Path);
        }

        var title = AsString(Prop(model, "title"));
        var subtitle = AsString(Prop(model, "subtitle"));
        var footerHeading = AsString(Prop(model, "footerHeading"));
        var footerText = AsString(Prop(model, "footerText"));
        var numberFormat = ResolveNumberFormat(model);

        var sections = new List<(string Heading, List<(string Label, string Value)> Rows)>();
        if (Prop(model, "sections") is JsonArray sectionArray)
        {
            foreach (var sectionNode in sectionArray)
            {
                if (sectionNode is not JsonObject section)
                {
                    continue;
                }

                var rows = new List<(string, string)>();
                if (Prop(section, "rows") is JsonArray rowArray)
                {
                    foreach (var rowNode in rowArray)
                    {
                        if (rowNode is JsonObject row)
                        {
                            rows.Add((AsString(Prop(row, "label")), RowValue(row, numberFormat)));
                        }
                    }
                }

                sections.Add((AsString(Prop(section, "heading")), rows));
            }
        }

        byte[] bytes;
        try
        {
            bytes = Document.Create(container =>
                {
                    container.Page(page =>
                    {
                        page.Size(PageSizes.A4);
                        page.Margin(2, Unit.Centimetre);
                        page.DefaultTextStyle(x => x.FontSize(10).FontColor(Colors.Grey.Darken4));

                        page.Header().Column(header =>
                        {
                            if (!string.IsNullOrEmpty(title))
                            {
                                header.Item().Text(title).FontSize(18).Bold();
                            }

                            if (!string.IsNullOrEmpty(subtitle))
                            {
                                header.Item().PaddingTop(2).Text(subtitle)
                                    .FontSize(11).FontColor(Colors.Grey.Darken1);
                            }

                            header.Item().PaddingTop(8).LineHorizontal(1).LineColor(Colors.Grey.Lighten1);
                        });

                        page.Content().PaddingVertical(10).Column(content =>
                        {
                            content.Spacing(14);

                            foreach (var section in sections)
                            {
                                content.Item().Column(sectionColumn =>
                                {
                                    if (!string.IsNullOrEmpty(section.Heading))
                                    {
                                        sectionColumn.Item().PaddingBottom(4).Text(section.Heading)
                                            .FontSize(11).Bold().FontColor(Colors.Blue.Darken2);
                                    }

                                    foreach (var (label, value) in section.Rows)
                                    {
                                        sectionColumn.Item().PaddingVertical(1).Row(row =>
                                        {
                                            row.ConstantItem(170).Text(label)
                                                .FontColor(Colors.Grey.Darken1);
                                            row.RelativeItem().Text(value);
                                        });
                                    }
                                });
                            }

                            if (!string.IsNullOrEmpty(footerText))
                            {
                                content.Item().PaddingTop(6).Border(1).BorderColor(Colors.Grey.Lighten1)
                                    .Background(Colors.Grey.Lighten4).Padding(8).Column(note =>
                                    {
                                        if (!string.IsNullOrEmpty(footerHeading))
                                        {
                                            note.Item().Text(footerHeading).Bold();
                                        }

                                        note.Item().PaddingTop(2).Text(footerText);
                                    });
                            }
                        });

                        page.Footer().AlignRight().Text(text =>
                        {
                            text.CurrentPageNumber();
                            text.Span(" / ");
                            text.TotalPages();
                        });
                    });
                })
                .GeneratePdf();
        }
        catch (Exception ex)
        {
            throw MeshAdapterPipelineExecutionException.PdfRenderFailed(nodeContext, ex);
        }

        nodeContext.Debug($"Rendered data-sheet PDF ({bytes.Length} bytes, {sections.Count} sections)");

        dataContext.Set(config.TargetPath, Convert.ToBase64String(bytes),
            config.DocumentMode, config.TargetValueKind, config.TargetValueWriteMode);

        if (!string.IsNullOrEmpty(config.ContentLengthTargetPath))
        {
            dataContext.Set(config.ContentLengthTargetPath, (long)bytes.Length,
                config.DocumentMode, config.TargetValueKind, config.TargetValueWriteMode);
        }

        await next(dataContext, nodeContext);
    }

    private static JsonNode? Prop(JsonObject obj, string name)
    {
        foreach (var pair in obj)
        {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }
        }

        return null;
    }

    private static string AsString(JsonNode? node)
    {
        return node?.ToString() ?? string.Empty;
    }

    /// <summary>
    /// Resolves the number format used for numeric row values: the model's
    /// optional <c>culture</c> (falling back to invariant when missing or
    /// unknown), with optional explicit <c>numberDecimalSeparator</c> /
    /// <c>numberGroupSeparator</c> overrides. The explicit separators make the
    /// output deterministic — container images without ICU silently fall back
    /// to invariant globalization, where a culture name alone formats with
    /// "." decimals regardless of the requested culture.
    /// </summary>
    private static NumberFormatInfo ResolveNumberFormat(JsonObject model)
    {
        var culture = CultureInfo.InvariantCulture;
        var cultureName = AsString(Prop(model, "culture"));
        if (!string.IsNullOrEmpty(cultureName))
        {
            try
            {
                culture = CultureInfo.GetCultureInfo(cultureName);
            }
            catch (CultureNotFoundException)
            {
                // keep invariant
            }
        }

        var numberFormat = (NumberFormatInfo)culture.NumberFormat.Clone();

        var decimalSeparator = AsString(Prop(model, "numberDecimalSeparator"));
        if (!string.IsNullOrEmpty(decimalSeparator))
        {
            numberFormat.NumberDecimalSeparator = decimalSeparator;
        }

        // An explicitly empty group separator is meaningful (no grouping), so
        // only the absence of the property keeps the culture's separator.
        if (Prop(model, "numberGroupSeparator") is { } groupSeparator)
        {
            numberFormat.NumberGroupSeparator = groupSeparator.ToString();
        }

        return numberFormat;
    }

    /// <summary>
    /// Builds a row's display value. A row may carry an optional numeric
    /// <c>format</c> (.NET format string, applied with the model's number
    /// format when the value is numeric) and an optional <c>suffix</c>
    /// (e.g. a currency code) appended to non-empty values.
    /// </summary>
    private static string RowValue(JsonObject row, NumberFormatInfo numberFormat)
    {
        var valueNode = Prop(row, "value");
        var format = AsString(Prop(row, "format"));

        string value;
        if (!string.IsNullOrEmpty(format) && TryGetDecimal(valueNode, out var number))
        {
            value = number.ToString(format, numberFormat);
        }
        else
        {
            value = AsString(valueNode);
        }

        var suffix = AsString(Prop(row, "suffix"));
        if (!string.IsNullOrEmpty(value) && !string.IsNullOrEmpty(suffix))
        {
            value = $"{value} {suffix}";
        }

        return value;
    }

    private static bool TryGetDecimal(JsonNode? node, out decimal number)
    {
        number = 0m;
        if (node is not JsonValue value)
        {
            return false;
        }

        if (value.TryGetValue<decimal>(out number))
        {
            return true;
        }

        if (value.TryGetValue<double>(out var doubleValue))
        {
            number = LegacyNumeric.ToDecimal(doubleValue);
            return true;
        }

        return value.TryGetValue<string>(out var text)
               && decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out number);
    }
}
