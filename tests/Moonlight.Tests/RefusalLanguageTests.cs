using System.Text.RegularExpressions;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

/// <summary>
/// C7 (#290): the clients show a refusal's sentence as the API wrote it, so an Arabic request gets an Arabic sentence.
/// The compiler asks for both languages wherever a refusal has a sentence of its own; the source check below asks that
/// the second one is really Arabic and ends as a sentence does.
/// </summary>
public class RefusalLanguageTests(PostgresFixture db) : Phase2TestBase(db)
{
    [Theory]
    [InlineData("en", "Only a completed or no-show visit can be corrected.")]
    [InlineData("ar", "يمكن تصحيح الزيارة المكتملة أو التي لم يحضر فيها المريض فقط.")]
    [InlineData(null, "يمكن تصحيح الزيارة المكتملة أو التي لم يحضر فيها المريض فقط.")]
    public async Task A_refusal_with_its_own_sentence_answers_in_the_language_of_the_request(string? language, string expected)
    {
        var patient = await World.NewPatientAsync();
        var id = await World.BookAsync(patient, await SlotAsync(TimeSpan.FromHours(2)));

        var refused = await ClinicAdmin.SendAsync(HttpMethod.Post, $"{Dash(id)}/correct-status", new { toStatus = "NoShow" }, language);

        Assert.Equal(409, refused.StatusCode);
        Assert.Equal("INVALID_TRANSITION", refused.Code);
        Assert.Equal(expected, refused["detail"].GetString());
    }

    [Theory]
    [InlineData("en", "The appointment is already Cancelled.")]
    [InlineData("ar", "حالة الموعد بالفعل: ملغي.")]
    public async Task A_status_inside_the_sentence_is_named_in_the_same_language(string language, string expected)
    {
        var patient = await World.NewPatientAsync();
        var id = await World.BookAsync(patient, await SlotAsync(TimeSpan.FromHours(30)));
        Assert.Equal(200, (await Staff.PostAsync($"{Dash(id)}/cancel", new { reason = "the doctor is away" })).StatusCode);

        var refused = await Staff.SendAsync(HttpMethod.Post, $"{Dash(id)}/cancel", new { reason = "the doctor is away" }, language);

        Assert.Equal(409, refused.StatusCode);
        Assert.Equal(expected, refused["detail"].GetString());
    }

    [Theory]
    [InlineData("en", "This installment has 400.00 EGP left; record no more than that against it.")]
    [InlineData("ar", "المتبقي على هذا القسط 400.00 جنيه، فلا يمكن تسجيل مبلغ أكبر منه.")]
    public async Task A_business_refusal_on_a_field_answers_in_the_language_of_the_request(string language, string expected)
    {
        Enable(FeatureKeys.DentalPlans, FeatureKeys.DentalInstallments);
        var patient = await World.NewPatientAsync();
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromHours(2)));
        var procedure = await ClinicAdmin.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "حشو", nameEn = "Filling", priceEgp = 400m });
        var plan = await DoctorSession.PostAsync($"/api/v1/dashboard/patients/{patient.User!.Id}/treatment-plans", new
        {
            title = "خطة",
            stages = new object[] { new { title = "مرحلة", items = new object[] { new { procedureId = procedure.Id } } } },
        });
        Assert.Equal(201, plan.StatusCode);
        // D8: a draft takes no payment, so the plan is started before the refusal this test is about.
        Assert.Equal(200, (await DoctorSession.PutAsync($"/api/v1/dashboard/treatment-plans/{plan.Id}", new { status = "Active" })).StatusCode);
        var installments = $"/api/v1/dashboard/treatment-plans/{plan.Id}/installments";
        var split = await DoctorSession.PostAsync($"{installments}/split", new { count = 1 });
        Assert.Equal(200, split.StatusCode);
        var installmentId = split["installments"][0].GetProperty("id").GetGuid();

        var refused = await Staff.SendAsync(HttpMethod.Post, $"{installments}/{installmentId}/payments", new { amountEgp = 500, method = "Cash" }, language);

        Assert.Equal(422, refused.StatusCode);
        Assert.Equal("VALIDATION_FAILED", refused.Code);
        Assert.Equal(expected, refused["errors"].GetProperty("amountEgp")[0].GetString());
    }

    // Two texts are easy to give and easy to give in the same language: every pair in the source is read.
    [Fact]
    public void Every_sentence_of_its_own_has_an_Arabic_text()
    {
        const string text = "\\$?\"((?:[^\"\\\\]|\\\\.)*)\"";
        var pair = new Regex($"(?:new ApiException\\(\\s*ErrorCodes\\.\\w+|Unprocessable\\(\\s*[^,()]+),\\s*{text},\\s*{text}");
        var missing = new List<string>();
        var count = 0;
        foreach (var file in Directory.EnumerateFiles(SourceRoot(), "*.cs", SearchOption.AllDirectories))
        {
            foreach (Match match in pair.Matches(File.ReadAllText(file)))
            {
                count++;
                var arabic = match.Groups[2].Value;
                if (!Regex.IsMatch(arabic, "\\p{IsArabic}") || !arabic.EndsWith('.') || Regex.IsMatch(match.Groups[1].Value, "\\p{IsArabic}"))
                {
                    missing.Add($"{Path.GetFileName(file)}: {match.Groups[1].Value} | {arabic}");
                }
            }
        }

        Assert.Empty(missing);
        Assert.True(count >= 80, $"Only {count} sentences were found: the pattern no longer matches the source.");
    }

    [Fact]
    public void Every_status_a_refusal_can_name_has_an_Arabic_name()
    {
        Assert.All(Enum.GetValues<AppointmentStatus>(), s => Assert.Matches("\\p{IsArabic}", s.InArabic()));
        Assert.All(Enum.GetValues<PaymentStatus>(), s => Assert.Matches("\\p{IsArabic}", s.InArabic()));
        Assert.All(Enum.GetValues<WaitingListStatus>(), s => Assert.Matches("\\p{IsArabic}", s.InArabic()));
    }

    private static string SourceRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Moonlight.Api");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("src/Moonlight.Api not found above the test binaries.");
    }
}
