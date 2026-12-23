using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.DoctorVerification;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Holidays;
using Moonlight.Api.Features.Insurance;
using Moonlight.Api.Features.Leaves;
using Moonlight.Api.Features.Reviews;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Catalog;

public sealed class CatalogService(
    MoonlightDbContext db,
    Language lang,
    TimeProvider clock,
    IOptions<BookingOptions> booking,
    FeatureService features,
    HolidayService holidays,
    DoctorLeaveService leaves,
    InsuranceService insurance,
    ReviewService reviews)
{
    public const int MaxSlotRangeDays = 14;

    // Published doctors at active clinics (and with an active login) are the only ones the public can see.
    public static IQueryable<Doctor> Visible(MoonlightDbContext db) =>
        db.Doctors.Where(d => d.IsPublished && d.Clinic!.IsActive && d.User!.IsActive);

    public async Task<List<SpecialtyDto>> SpecialtiesAsync(CancellationToken ct)
    {
        // The list is shown in its fixed order (general branches first, then the dental ones), not alphabetically:
        // an alphabetical list in Arabic put a dental branch at the top of a platform for every specialty.
        var rows = await db.Specialties.AsNoTracking().OrderBy(s => s.SortOrder).ThenBy(s => s.Id).ToListAsync(ct);
        return rows.Select(s => new SpecialtyDto(s.Id, lang.Pick(s.NameAr, s.NameEn), ReferenceData.IsDentalSpecialty(s.Id), s.Slug)).ToList();
    }

    /// <summary>
    /// The governorates and cities a patient picks from, in the language they are reading. The public list is the
    /// platform's own place table, not the towns that happen to have a clinic today: a patient sets where they are before
    /// there is a clinic there, and the filters still work with nothing nearby.
    /// </summary>
    public async Task<List<PlaceGovernorateDto>> PlacesAsync(CancellationToken ct)
    {
        var governorates = await db.Governorates.AsNoTracking()
            .Where(g => g.IsActive)
            .OrderBy(g => g.SortOrder).ThenBy(g => g.NameEn)
            .ToListAsync(ct);
        var cities = await db.Cities.AsNoTracking()
            .Where(c => c.IsActive)
            .OrderBy(c => c.SortOrder).ThenBy(c => c.NameEn)
            .ToListAsync(ct);
        return governorates
            .Select(g => new PlaceGovernorateDto(
                g.Id,
                g.Code,
                lang.Pick(g.NameAr, g.NameEn),
                g.NameAr,
                g.NameEn,
                cities.Where(c => c.GovernorateId == g.Id)
                    .Select(c => new PlaceCityDto(c.Id, lang.Pick(c.NameAr, c.NameEn), c.NameAr, c.NameEn))
                    .ToList()))
            .ToList();
    }

    public Task<List<string>> CitiesAsync(CancellationToken ct) =>
        Visible(db).Select(d => d.Clinic!.City).Distinct().OrderBy(c => c).ToListAsync(ct);

    /// <summary>The governorates that have at least one visible doctor: the platform searches by region, not only by town.</summary>
    public Task<List<string>> RegionsAsync(CancellationToken ct) =>
        Visible(db).Select(d => d.Clinic!.Region).Distinct().OrderBy(r => r).ToListAsync(ct);

    /// <summary>One active clinic by its slug, for its public page and for the /c short link.</summary>
    /// <summary>True when the slug is a published doctor at an active clinic (the /d short link).</summary>
    public Task<bool> DoctorIsVisibleAsync(string slug, CancellationToken ct) => Visible(db).AnyAsync(d => d.Slug == slug, ct);

    public async Task<ClinicPageDto> GetClinicAsync(string slug, CancellationToken ct)
    {
        var clinic = await db.Clinics.AsNoTracking().FirstOrDefaultAsync(c => c.Slug == slug && c.IsActive, ct)
            ?? throw ApiException.NotFound();
        var doctors = await Visible(db).AsNoTracking().CountAsync(d => d.ClinicId == clinic.Id, ct);
        return new ClinicPageDto(
            clinic.Id,
            clinic.Slug,
            lang.Pick(clinic.NameAr, clinic.NameEn),
            lang.Pick(clinic.AddressAr, clinic.AddressEn),
            clinic.City,
            clinic.Region,
            clinic.Phone,
            clinic.Latitude,
            clinic.Longitude,
            clinic.Timezone,
            clinic.LogoUrl,
            clinic.CoverImageUrl,
            doctors,
            features.IsEnabled(FeatureKeys.ClinicReports, clinic.Id));
    }

    public async Task<PagedResult<DoctorSummaryDto>> SearchDoctorsAsync(
        Guid? specialtyId,
        string? city,
        string? region,
        string? clinic,
        string? q,
        Guid? insuranceProviderId,
        Guid? nearGovernorateId,
        Guid? nearCityId,
        PageRequest page,
        CancellationToken ct)
    {
        var query = Visible(db).AsNoTracking();
        if (insuranceProviderId is { } provider)
        {
            var withInsurance = await EnabledClinicsAsync(FeatureKeys.Insurance, ct);
            query = query.Where(d => withInsurance.Contains(d.ClinicId)
                && db.DoctorInsuranceProviders.Any(i => i.DoctorId == d.Id && i.InsuranceProviderId == provider && i.InsuranceProvider!.IsActive));
        }

        if (specialtyId is { } specialty)
        {
            query = query.Where(d => d.SpecialtyId == specialty);
        }

        if (!string.IsNullOrWhiteSpace(city))
        {
            var cityName = city.Trim();
            query = query.Where(d => EF.Functions.ILike(d.Clinic!.City, cityName));
        }

        if (!string.IsNullOrWhiteSpace(region))
        {
            var regionName = region.Trim();
            query = query.Where(d => EF.Functions.ILike(d.Clinic!.Region, regionName));
        }

        if (!string.IsNullOrWhiteSpace(clinic))
        {
            // A clinic's page lists its own doctors: the slug is what the /c link and the clinic page carry.
            var clinicSlug = clinic.Trim();
            query = query.Where(d => d.Clinic!.Slug == clinicSlug);
        }

        if (!string.IsNullOrWhiteSpace(q))
        {
            // What the patient typed is matched against the doctor's name, the clinic's name and the specialty:
            // "Smile" finds the clinic's doctors and "أسنان" finds everyone who works in dentistry, instead of an
            // empty result that reads as "nothing here".
            var pattern = "%" + q.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            query = query.Where(d =>
                EF.Functions.ILike(d.NameEn, pattern) || EF.Functions.ILike(d.NameAr, pattern)
                || EF.Functions.ILike(d.Clinic!.NameEn, pattern) || EF.Functions.ILike(d.Clinic!.NameAr, pattern)
                || EF.Functions.ILike(d.Specialty!.NameEn, pattern) || EF.Functions.ILike(d.Specialty!.NameAr, pattern));
        }

        // A patient's own area first: their city, then their governorate, then everything else by name. This only
        // decides the order: the filters decide which clinics are in the list, so a clinic elsewhere is still there when
        // the patient wants to look outside their area. Guid.Empty never matches, which is what a missing place means.
        var nearCity = nearCityId ?? Guid.Empty;
        var nearGovernorate = nearGovernorateId ?? Guid.Empty;
        var ordered = query
            .OrderBy(d => d.Clinic!.CityId == nearCity ? 0 : 1)
            .ThenBy(d => d.Clinic!.GovernorateId == nearGovernorate ? 0 : 1);
        ordered = lang.IsEnglish
            ? ordered.ThenBy(d => d.NameEn).ThenBy(d => d.Id)
            : ordered.ThenBy(d => d.NameAr).ThenBy(d => d.Id);

        return await ordered.Include(d => d.Specialty).Include(d => d.Clinic).ToPagedAsync(
            page,
            async rows =>
            {
                var ids = rows.Select(d => d.Id).ToList();
                var withInsurance = await EnabledClinicsAsync(FeatureKeys.Insurance, ct);
                var accepted = (await insurance.AcceptedByDoctorAsync(ids, ct))
                    .Where(a => rows.Any(d => d.Id == a.Key && withInsurance.Contains(d.ClinicId)))
                    .ToDictionary(a => a.Key, a => a.Value);
                var ratings = await reviews.RatingsAsync(ids, ct);
                var next = await NextAvailableAsync(rows, ct);
                var verified = await DoctorVerificationBadges.VerifiedDoctorIdsAsync(db, features, rows, ct);
                return (IReadOnlyList<DoctorSummaryDto>)rows
                    .Select(d => ToSummary(d, accepted.GetValueOrDefault(d.Id) ?? [], ratings.GetValueOrDefault(d.Id), next.GetValueOrDefault(d.Id), verified.Contains(d.Id)))
                    .ToList();
            },
            ct);
    }

    public async Task<DoctorProfileDto> GetDoctorAsync(string idOrSlug, CancellationToken ct)
    {
        var doctor = await FindVisibleAsync(idOrSlug, ct);
        var services = await db.Services.AsNoTracking()
            .Where(s => s.DoctorId == doctor.Id && s.IsActive)
            .OrderBy(s => s.DurationMinutes).ThenBy(s => s.Id)
            .ToListAsync(ct);
        var clinic = doctor.Clinic!;
        var accepted = features.IsEnabled(FeatureKeys.Insurance, doctor.ClinicId) ? await insurance.AcceptedByDoctorAsync([doctor.Id], ct) : [];
        var ratings = await reviews.RatingsAsync([doctor.Id], ct);
        return new DoctorProfileDto(
            doctor.Id,
            doctor.Slug,
            lang.Pick(doctor.NameAr, doctor.NameEn),
            lang.PickOptional(doctor.BioAr, doctor.BioEn),
            doctor.PhotoUrl,
            new SpecialtyDto(doctor.Specialty!.Id, lang.Pick(doctor.Specialty.NameAr, doctor.Specialty.NameEn), ReferenceData.IsDentalSpecialty(doctor.Specialty.Id), doctor.Specialty.Slug),
            new ClinicDetailDto(
                clinic.Id,
                clinic.Slug,
                lang.Pick(clinic.NameAr, clinic.NameEn),
                lang.Pick(clinic.AddressAr, clinic.AddressEn),
                clinic.City,
                clinic.Phone,
                clinic.Latitude,
                clinic.Longitude,
                clinic.Timezone),
            doctor.YearsExperience,
            PricesVisible(doctor) ? doctor.ConsultationFeeEgp : null,
            services.Select(s => new PublicServiceDto(s.Id, lang.Pick(s.NameAr, s.NameEn), s.DurationMinutes, PricesVisible(doctor) ? s.PriceEgp : null)).ToList(),
            OffersVideoPublic(doctor),
            accepted.GetValueOrDefault(doctor.Id) ?? [],
            ratings.GetValueOrDefault(doctor.Id),
            (await DoctorVerificationBadges.VerifiedDoctorIdsAsync(db, features, [doctor], ct)).Contains(doctor.Id),
            FavoritesPublic(doctor));
    }

    public async Task<DoctorSlotsDto> GetOpenSlotsAsync(string idOrSlug, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var doctor = await FindVisibleAsync(idOrSlug, ct);
        var zone = ClinicTime.FindZone(doctor.Clinic!.Timezone);
        var now = clock.GetUtcNow().UtcDateTime;

        var fromDate = from ?? ClinicTime.LocalDate(now, zone);
        var toDate = to ?? fromDate.AddDays(MaxSlotRangeDays - 1);
        if (toDate < fromDate || toDate.DayNumber - fromDate.DayNumber + 1 > MaxSlotRangeDays)
        {
            throw ApiException.Validation("to", $"The range must be between 1 and {MaxSlotRangeDays} days.");
        }

        var (start, end) = ClinicTime.DayRangeUtc(fromDate, toDate, zone);
        var earliest = now.AddMinutes(booking.Value.MinLeadMinutes);
        var slots = await db.Slots.AsNoTracking()
            .Where(s => s.DoctorId == doctor.Id && s.Status == SlotStatus.Open && s.StartsAt >= start && s.StartsAt < end && s.StartsAt >= earliest)
            .OrderBy(s => s.StartsAt)
            .ToListAsync(ct);

        // Holiday dates (holidayCalendar) are not bookable: their slots are left out and the dates are listed separately.
        var closed = await holidays.ClosedAsync(doctor.ClinicId, fromDate, toDate, ct);
        if (closed.Count > 0)
        {
            slots = slots.Where(s => !closed.ContainsKey(ClinicTime.LocalDate(s.StartsAt, zone))).ToList();
        }

        // The doctor's own leave (doctorLeave) hides his slots the same way, and the day says why in closedDays.
        var leave = await leaves.ActiveDatesAsync(doctor.ClinicId, doctor.Id, fromDate, toDate, ct);
        if (leave.Count > 0)
        {
            slots = slots.Where(s => !leave.Contains(ClinicTime.LocalDate(s.StartsAt, zone))).ToList();
        }

        var days = slots
            .GroupBy(s => ClinicTime.LocalDate(s.StartsAt, zone))
            .OrderBy(g => g.Key)
            .Select(g => new SlotDayDto(
                g.Key,
                g.Select(s => new PublicSlotDto(s.Id, s.StartsAt, s.EndsAt, ClinicTime.ToLocal(s.StartsAt, zone).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture))).ToList()))
            .ToList();
        var closedDates = closed.Values.OrderBy(h => h.Date).Select(h => new ClosedDateDto(h.Date, lang.Pick(h.NameAr, h.NameEn))).ToList();
        var closedDays = await ClosedDaysAsync(doctor, fromDate, toDate, start, end, zone, now, days, closed, leave, ct);
        return new DoctorSlotsDto(doctor.Id, doctor.Clinic.Timezone, days, closedDates, closedDays);
    }

    // Every date in the range that has no open slot, with the reason, so a client can say "closed on Fridays" instead of
    // showing the same empty day as an unpublished schedule. Past dates are left out: nothing there is a surprise.
    private async Task<List<ClosedDayDto>> ClosedDaysAsync(
        Doctor doctor,
        DateOnly fromDate,
        DateOnly toDate,
        DateTime start,
        DateTime end,
        TimeZoneInfo zone,
        DateTime now,
        IReadOnlyCollection<SlotDayDto> days,
        IReadOnlyDictionary<DateOnly, ClinicHoliday> closed,
        IReadOnlySet<DateOnly> leave,
        CancellationToken ct)
    {
        var today = ClinicTime.LocalDate(now, zone);
        var open = days.Select(d => d.Date).ToHashSet();
        var anySlotDays = (await db.Slots.AsNoTracking()
                .Where(s => s.DoctorId == doctor.Id && s.StartsAt >= start && s.StartsAt < end)
                .Select(s => s.StartsAt)
                .ToListAsync(ct))
            .Select(s => ClinicTime.LocalDate(s, zone)).ToHashSet();
        // Rules are a jsonb column: read them, then union the weekdays in memory.
        var workingDays = (await db.WorkingHoursTemplates.AsNoTracking()
                .Where(t => t.ClinicId == doctor.ClinicId)
                .Select(t => t.Rules)
                .ToListAsync(ct))
            .SelectMany(rules => rules).Select(rule => rule.DayOfWeek).Distinct().ToList();

        var result = new List<ClosedDayDto>();
        for (var date = fromDate; date <= toDate; date = date.AddDays(1))
        {
            if (date < today || open.Contains(date))
            {
                continue;
            }

            if (closed.TryGetValue(date, out var holiday))
            {
                // A day that is both a clinic holiday and a doctor's leave is the clinic's: the whole clinic is shut.
                result.Add(new ClosedDayDto(date, ClosedDayReasons.Holiday, lang.Pick(holiday.NameAr, holiday.NameEn)));
            }
            else if (leave.Contains(date))
            {
                result.Add(new ClosedDayDto(date, ClosedDayReasons.DoctorLeave, null));
            }
            else if (anySlotDays.Contains(date))
            {
                // Slots were published for the day and every one of them is taken or has started.
                result.Add(new ClosedDayDto(date, ClosedDayReasons.Full, null));
            }
            else if (workingDays.Count > 0 && !workingDays.Contains(date.DayOfWeek))
            {
                result.Add(new ClosedDayDto(date, ClosedDayReasons.WeeklyClosed, null));
            }
            else
            {
                result.Add(new ClosedDayDto(date, ClosedDayReasons.NotPublished, null));
            }
        }

        return result;
    }

    private async Task<Doctor> FindVisibleAsync(string idOrSlug, CancellationToken ct)
    {
        var query = Visible(db).AsNoTracking().Include(d => d.Clinic).Include(d => d.Specialty);
        var doctor = Guid.TryParse(idOrSlug, out var id)
            ? await query.FirstOrDefaultAsync(d => d.Id == id, ct)
            : await query.FirstOrDefaultAsync(d => d.Slug == idOrSlug, ct);
        return doctor ?? throw ApiException.NotFound();
    }

    // The switches are per clinic, so a platform-wide list asks which clinics have the switch on.
    private async Task<HashSet<Guid>> EnabledClinicsAsync(string key, CancellationToken ct)
    {
        var ids = await db.Clinics.AsNoTracking().Select(c => c.Id).ToListAsync(ct);
        return ids.Where(id => features.IsEnabled(key, id)).ToHashSet();
    }

    private bool OffersVideoPublic(Doctor d) => d.OffersVideo && features.IsEnabled(FeatureKeys.VideoConsultation, d.ClinicId);

    /// <summary>The doctor's own clinic's favourites switch, asked with the clinic id rather than the deployment default.</summary>
    private bool FavoritesPublic(Doctor d) => features.IsEnabled(FeatureKeys.FavoriteDoctors, d.ClinicId);

    // Prices show only when the clinic keeps its own switch on and the platform admin's publicPrices feature is on for it.
    private bool PricesVisible(Clinic clinic) => clinic.ShowPrices && features.IsEnabled(FeatureKeys.PublicPrices, clinic.Id);

    // A doctor may hide his own prices on top of that. The clinic's switch and the platform's win: either of them being
    // off hides every price in that clinic whatever the doctor chose.
    private bool PricesVisible(Doctor doctor) => doctor.ShowPrices && PricesVisible(doctor.Clinic!);

    // The nearest slot each card could book, so a list can say when the doctor is next free without a request per card.
    // The rules are the slots endpoint's own: open slots only, past the booking lead time, and never a date the clinic
    // keeps closed for a holiday or the doctor himself is away.
    private async Task<Dictionary<Guid, DateTime?>> NextAvailableAsync(IReadOnlyList<Doctor> rows, CancellationToken ct)
    {
        var ids = rows.Select(d => d.Id).ToList();
        var earliest = clock.GetUtcNow().UtcDateTime.AddMinutes(booking.Value.MinLeadMinutes);
        var candidates = await db.Slots.AsNoTracking()
            .Where(s => ids.Contains(s.DoctorId) && s.Status == SlotStatus.Open && s.StartsAt >= earliest)
            .GroupBy(s => s.DoctorId)
            .Select(g => new { DoctorId = g.Key, StartsAt = g.Min(s => s.StartsAt) })
            .ToListAsync(ct);
        var next = candidates.ToDictionary(c => c.DoctorId, c => (DateTime?)c.StartsAt);

        var closedByClinic = new Dictionary<Guid, HashSet<DateOnly>>();
        var leaveByDoctor = new Dictionary<Guid, HashSet<DateOnly>>();
        foreach (var doctor in rows.Where(d => next.ContainsKey(d.Id) && next[d.Id] is not null))
        {
            if (!closedByClinic.TryGetValue(doctor.ClinicId, out var closed))
            {
                var zone = ClinicTime.FindZone(doctor.Clinic!.Timezone);
                var fromDate = ClinicTime.LocalDate(earliest, zone);
                closed = (await holidays.ClosedAsync(doctor.ClinicId, fromDate, fromDate.AddDays(MaxSlotRangeDays - 1), ct))
                    .Keys.ToHashSet();
                closedByClinic[doctor.ClinicId] = closed;
            }

            if (!leaveByDoctor.TryGetValue(doctor.Id, out var away))
            {
                var leaveFrom = ClinicTime.LocalDate(earliest, zoneOf(doctor));
                away = await leaves.ActiveDatesAsync(doctor.ClinicId, doctor.Id, leaveFrom, leaveFrom.AddDays(MaxSlotRangeDays - 1), ct);
                leaveByDoctor[doctor.Id] = away;
            }

            if (closed.Count == 0 && away.Count == 0)
            {
                continue;
            }

            // A holiday or a leave is rare, so walking past one costs at most a read or two.
            while (next[doctor.Id] is { } candidate
                && (closed.Contains(ClinicTime.LocalDate(candidate, zoneOf(doctor)))
                    || away.Contains(ClinicTime.LocalDate(candidate, zoneOf(doctor)))))
            {
                var date = ClinicTime.LocalDate(candidate, zoneOf(doctor));
                var (_, endOfDay) = ClinicTime.DayRangeUtc(date, date, zoneOf(doctor));
                next[doctor.Id] = await db.Slots.AsNoTracking()
                    .Where(s => s.DoctorId == doctor.Id && s.Status == SlotStatus.Open && s.StartsAt >= endOfDay)
                    .OrderBy(s => s.StartsAt)
                    .Select(s => (DateTime?)s.StartsAt)
                    .FirstOrDefaultAsync(ct);
            }
        }

        return next;

        static TimeZoneInfo zoneOf(Doctor d) => ClinicTime.FindZone(d.Clinic!.Timezone);
    }

    private DoctorSummaryDto ToSummary(Doctor d, IReadOnlyList<InsuranceProviderRefDto> accepted, RatingDto? rating, DateTime? nextAvailableAt, bool verified) => new(
        d.Id,
        d.Slug,
        lang.Pick(d.NameAr, d.NameEn),
        d.PhotoUrl,
        new SpecialtyDto(d.Specialty!.Id, lang.Pick(d.Specialty.NameAr, d.Specialty.NameEn), ReferenceData.IsDentalSpecialty(d.Specialty.Id), d.Specialty.Slug),
        new ClinicSummaryDto(d.Clinic!.Id, d.Clinic.Slug, lang.Pick(d.Clinic.NameAr, d.Clinic.NameEn), d.Clinic.City),
        d.YearsExperience,
        PricesVisible(d) ? d.ConsultationFeeEgp : null,
        OffersVideoPublic(d),
        accepted,
        rating,
        nextAvailableAt,
        verified,
        FavoritesPublic(d));
}
