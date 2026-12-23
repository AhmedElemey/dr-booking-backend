using Moonlight.Api.Common;
using Moonlight.Api.Domain;

namespace Moonlight.Api.Features.Records;

/// <summary>
/// One template as the text of a prescription: the drug first, then whatever the doctor filled in, one drug per line -
/// the same shape the dashboard's picker has put into the editor since #162, so the patient's view of a prescription
/// does not change when it is written from the server instead of by hand.
/// </summary>
/// <remarks>
/// F3 question 1 - free text or structured lines that print as a table - is Ahmed's and is unanswered, so free text is
/// the reversible default (plan F3.2). This file is the only place that changes when he answers.
/// </remarks>
public static class PrescriptionTemplateRenderer
{
    /// <summary>What separates the parts of one drug line.</summary>
    public const string PartSeparator = " - ";

    /// <summary>One drug line as the doctor reads it.</summary>
    public static string RenderLine(PrescriptionTemplateItem item)
    {
        // A line without a drug is not a prescription line: it would print an empty bullet, so the whole apply is
        // refused rather than writing a prescription the doctor cannot read back.
        if (string.IsNullOrWhiteSpace(item.Drug))
        {
            throw ApiException.Validation("template", "A template line has no drug name, so it cannot become a prescription.");
        }

        return string.Join(PartSeparator, Parts(item));
    }

    /// <summary>The whole template, one drug per line, in the order the doctor saved it.</summary>
    public static string Render(IEnumerable<PrescriptionTemplateItem> items) =>
        string.Join("\n", items.OrderBy(i => i.SortOrder).ThenBy(i => i.Id).Select(RenderLine));

    private static IEnumerable<string> Parts(PrescriptionTemplateItem item)
    {
        foreach (var part in new[] { item.Drug, item.Dose, item.Frequency, item.Duration, item.Instructions })
        {
            if (!string.IsNullOrWhiteSpace(part))
            {
                yield return part.Trim();
            }
        }
    }
}
