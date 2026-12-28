using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Console.Features.Audit;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Auth;
using Moonlight.Api.Features.Dashboard;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Places;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Admin;

public sealed record CreateClinicDto(
    string? NameAr,
    string? NameEn,
    string? AddressAr,
    string? AddressEn,
    string? City,
    string? Phone,
    double? Latitude,
    double? Longitude,
    string? Timezone,
    string? Slug,
    string? Region,
    // The platform's place list. A form that sends these gets the clinic's city and governorate from the rows; one that
    // still sends only names is matched against the same list, so no clinic can land in a town the platform dropped.
    Guid? GovernorateId = null,
    Guid? CityId = null);

public sealed record SetActiveDto(bool? IsActive);

/// <summary>The clinic the flag is about. Optional while a person holds one membership; required once they hold more.</summary>
public sealed record SetAdminDto(bool? IsAdmin, Guid? ClinicId = null);

public sealed record CreateUserDto(string? Phone, string? FullName, UserRole? Role, string? NameAr, string? NameEn, Guid? SpecialtyId, bool? IsAdmin);

public sealed record AdminUserDto(Guid Id, string Phone, string? FullName, UserRole Role, bool IsActive, Guid? ClinicId, Guid? DoctorId, bool? IsAdmin, Guid? SpecialtyId = null);

/// <summary>One member of a clinic as the console lists them: who they are, the role they hold there, and whether they administer it.</summary>
public sealed record AdminClinicMemberDto(Guid UserId, UserRole Role, string? FullName, string Phone, bool IsActive, bool IsClinicAdmin, Guid? DoctorId);

/// <summary>
/// One switch as a clinic has it. <c>Platform</c> marks the keys that answer for the whole deployment: a clinic cannot
/// override them, so the console shows them read-only instead of offering a switch the API would refuse.
/// </summary>
public sealed record AdminFeatureValueDto(bool Effective, bool HasOverride, bool Platform);

public sealed record AdminClinicFeaturesDto(
    Guid ClinicId,
    decimal? DepositAmountEgp,
    IReadOnlyDictionary<string, AdminFeatureValueDto> Features);

public sealed record UpdateClinicFeaturesDto(
    Dictionary<string, bool?>? Features,
    decimal? DepositAmountEgp,
    bool? ClearDepositAmountEgp);

public sealed class AdminService(
    MoonlightDbContext db,
    CurrentUser current,
    TimeProvider clock,
    FeatureService features,
    ClinicFeatureOverrides overrides,
    AuditLog audit,
    PlacesService places)
{
    /// <summary>
    /// Every member of one clinic, paged: the people who hold a membership there, not only the ones added in this
    /// session. The role and the admin flag are the membership's; the name, phone and active state are the account's.
    /// </summary>
    public async Task<PagedResult<AdminClinicMemberDto>> ListMembersAsync(Guid clinicId, PageRequest page, string? q, CancellationToken ct)
    {
        _ = await db.Clinics.AsNoTracking().FirstOrDefaultAsync(c => c.Id == clinicId, ct) ?? throw ApiException.NotFound();

        var query = db.Memberships.AsNoTracking()
            .Where(m => m.ClinicId == clinicId)
            .Select(m => new
            {
                m.UserId,
                m.Role,
                m.IsClinicAdmin,
                m.CreatedAt,
                Phone = m.User!.Phone,
                FullName = m.User!.FullName,
                IsActive = m.User!.IsActive,
                DoctorId = db.Doctors.IgnoreQueryFilters()
                    .Where(d => d.UserId == m.UserId && d.ClinicId == clinicId)
                    .Select(d => (Guid?)d.Id)
                    .FirstOrDefault(),
            });

        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim();
            // The stored phone is the normalized one (+20...), so a search typed the local way (010...) is normalized the
            // way the create path normalizes it before it is compared. The raw term still matches a name or a stored phone.
            var normalized = PhoneNumber.TryNormalize(term, out var phone) ? phone : null;
            query = query.Where(m =>
                (m.FullName != null && m.FullName.Contains(term))
                || m.Phone.Contains(term)
                || (normalized != null && m.Phone == normalized));
        }

        return await query
            .OrderBy(m => m.CreatedAt).ThenBy(m => m.UserId)
            .ToPagedAsync(
                page,
                rows => Task.FromResult<IReadOnlyList<AdminClinicMemberDto>>(rows
                    .Select(m => new AdminClinicMemberDto(m.UserId, m.Role, m.FullName, m.Phone, m.IsActive, m.IsClinicAdmin, m.DoctorId))
                    .ToList()),
                ct);
    }

    public async Task<AdminClinicFeaturesDto> GetFeaturesAsync(Guid clinicId, CancellationToken ct)
    {
        var clinic = await db.Clinics.AsNoTracking().FirstOrDefaultAsync(c => c.Id == clinicId, ct)
            ?? throw ApiException.NotFound();
        return FeaturesDto(clinic);
    }

    public async Task<AdminClinicFeaturesDto> UpdateFeaturesAsync(Guid clinicId, UpdateClinicFeaturesDto request, CancellationToken ct)
    {
        var unknown = request.Features is null ? [] : request.Features.Keys.Where(k => !FeatureKeys.All.Contains(k)).ToList();
        var platform = request.Features is null ? [] : request.Features.Keys.Where(FeatureKeys.Platform.Contains).ToList();
        new ValidationErrors()
            .Require(unknown.Count == 0, "features", "unknown feature key: " + string.Join(", ", unknown))
            .Require(platform.Count == 0, "features", "platform feature keys cannot be overridden per clinic: " + string.Join(", ", platform))
            .Require(request.DepositAmountEgp is null or >= 0, "depositAmountEgp", "depositAmountEgp must be zero or more.")
            .ThrowIfAny();

        var clinic = await db.Clinics.FirstOrDefaultAsync(c => c.Id == clinicId, ct) ?? throw ApiException.NotFound();

        if (request.Features is { } changes)
        {
            var rows = await db.ClinicFeatureOverrides.Where(o => o.ClinicId == clinicId).ToListAsync(ct);
            var actor = await ActorAsync(ct);
            foreach (var (key, value) in changes)
            {
                var row = rows.FirstOrDefault(o => o.Key == key);
                // What the clinic had before this request: null is "no override, the deployment's value applies".
                var before = row?.Enabled;
                if (value is null)
                {
                    if (row is not null)
                    {
                        db.ClinicFeatureOverrides.Remove(row);
                    }
                }
                else if (row is null)
                {
                    db.ClinicFeatureOverrides.Add(new ClinicFeatureOverride
                    {
                        ClinicId = clinicId,
                        Key = key,
                        Enabled = value.Value,
                        // The platform set it, so the clinic's own settings screen cannot change it back.
                        Pinned = true,
                        UpdatedAt = clock.GetUtcNow().UtcDateTime,
                    });
                }
                else
                {
                    row.Enabled = value.Value;
                    row.Pinned = true;
                    row.UpdatedAt = clock.GetUtcNow().UtcDateTime;
                }

                // A switch asked for the value it already has changes nothing, so it writes nothing. Everything else is
                // written down with the key and both values, in the same save as the override itself.
                if (before != value)
                {
                    audit.Add(actor, "feature.changed", clinicId, new { key, from = before, to = value });
                }
            }
        }

        // A deposit is only ever charged through an online checkout, and online payment is off for the whole platform: the
        // column stays for when a clinic gets its own Paymob account, but nothing sets it and the console no longer shows
        // the field. A value sent anyway is ignored rather than stored, and the response reports null.
        clinic.DepositAmountEgp = null;

        await db.SaveChangesAsync(ct);

        var remaining = await db.ClinicFeatureOverrides.AsNoTracking()
            .Where(o => o.ClinicId == clinicId)
            .ToDictionaryAsync(o => o.Key, o => o.Enabled, ct);
        overrides.SetLocal(clinicId, remaining);
        return FeaturesDto(clinic);
    }

    private AdminClinicFeaturesDto FeaturesDto(Domain.Clinic clinic)
    {
        var values = FeatureKeys.All.ToDictionary(
            key => key,
            key =>
            {
                var over = overrides.Get(clinic.Id, key);
                return new AdminFeatureValueDto(over ?? features.IsEnabled(key), over is not null, FeatureKeys.Platform.Contains(key));
            });
        return new AdminClinicFeaturesDto(clinic.Id, clinic.DepositAmountEgp, values);
    }

    /// <summary>The admin behind this call, as the console's audit trail names them: their email, never a bare id.</summary>
    private async Task<string> ActorAsync(CancellationToken ct) =>
        await db.Users.AsNoTracking().Where(u => u.Id == current.Id).Select(u => u.Email).FirstOrDefaultAsync(ct)
        ?? current.Id.ToString();

    /// <summary>
    /// The platform's clinics, optionally narrowed by a search term (a name, a slug or a city) and by whether the clinic
    /// is active. The console had neither, so managing more than a screenful meant scrolling (QA C-20).
    /// </summary>
    public async Task<PagedResult<ClinicDto>> ListClinicsAsync(PageRequest page, string? search, bool? isActive, CancellationToken ct)
    {
        var query = db.Clinics.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            query = query.Where(c =>
                EF.Functions.ILike(c.NameEn, $"%{term}%")
                || EF.Functions.ILike(c.NameAr, $"%{term}%")
                || EF.Functions.ILike(c.Slug, $"%{term}%")
                || EF.Functions.ILike(c.City, $"%{term}%"));
        }

        if (isActive is { } active)
        {
            query = query.Where(c => c.IsActive == active);
        }

        // The console reads the same clinic DTO as the dashboard, so it answers the same dental question for every row
        // in one query instead of one per clinic.
        var dentalClinics = await DentalClinicIdsAsync(ct);
        return await query.OrderBy(c => c.NameEn).ThenBy(c => c.Id).ToPagedAsync(
            page,
            rows => Task.FromResult<IReadOnlyList<ClinicDto>>(
                rows.Select(c => ClinicManagementService.ToDto(c, dentalClinics.Contains(c.Id))).ToList()),
            ct);
    }

    /// <summary>
    /// One clinic by its id. The console's clinic page used to find its row by reading the first hundred clinics, so a
    /// clinic past that point opened under a generic title (QA C-17), and an id that does not exist drew an empty page
    /// instead of saying so (QA C-18).
    /// </summary>
    public async Task<ClinicDto> GetClinicAsync(Guid id, CancellationToken ct)
    {
        var clinic = await db.Clinics.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct) ?? throw ApiException.NotFound();
        return ClinicManagementService.ToDto(clinic, await IsDentalClinicAsync(clinic.Id, ct));
    }

    public async Task<ClinicDto> CreateClinicAsync(CreateClinicDto request, CancellationToken ct)
    {
        // Adding a clinic is platform work (the console), not a clinic feature: multiBranch only decides whether the
        // dashboard shows more than one branch, so it must never block creating the second clinic here.
        var (place, phone, timezone, slug) = await ValidClinicFieldsAsync(request, null, ct);
        var clinic = new Clinic
        {
            NameAr = request.NameAr!.Trim(),
            NameEn = request.NameEn!.Trim(),
            Slug = slug ?? await UniqueClinicSlugAsync(request.NameEn!, ct),
            Region = place.Governorate.NameEn,
            AddressAr = request.AddressAr!.Trim(),
            AddressEn = request.AddressEn!.Trim(),
            City = place.City.NameEn,
            GovernorateId = place.Governorate.Id,
            CityId = place.City.Id,
            Phone = phone,
            Latitude = request.Latitude,
            Longitude = request.Longitude,
            Timezone = timezone,
            CreatedAt = clock.GetUtcNow().UtcDateTime,
        };
        db.Clinics.Add(clinic);
        audit.Add(await ActorAsync(ct), "clinic.created", clinic.Id, new
        {
            nameAr = clinic.NameAr,
            nameEn = clinic.NameEn,
            slug = clinic.Slug,
            city = clinic.City,
            region = clinic.Region,
            governorateId = clinic.GovernorateId,
            cityId = clinic.CityId,
        });
        await db.SaveChangesAsync(ct);

        // A new clinic starts without the dental chart and its first dentist opens it (Ahmed, Dec 19, 2026). The clinics
        // that already exist have no row here and keep the chart they have today, which is the deployment default.
        db.ClinicFeatureOverrides.Add(new ClinicFeatureOverride
        {
            ClinicId = clinic.Id,
            Key = FeatureKeys.DentalChart,
            Enabled = false,
            UpdatedAt = clock.GetUtcNow().UtcDateTime,
        });
        await db.SaveChangesAsync(ct);

        // The cached "only clinic of the deployment" changes with the first clinic.
        await overrides.RefreshAsync(ct);
        // A clinic is created with no doctors, so it is not a dental clinic yet.
        return ClinicManagementService.ToDto(clinic, isDental: false);
    }

    /// <summary>
    /// Correcting a clinic's own row: the console could change a clinic's switches and suspend it, and nothing else,
    /// so a clinic with a wrong phone or a city the platform does not serve stayed that way for patients (QA C-19).
    /// The rules are the create rules, and the change goes into the audit trail with what it replaced.
    /// </summary>
    public async Task<ClinicDto> UpdateClinicAsync(Guid id, CreateClinicDto request, CancellationToken ct)
    {
        var clinic = await db.Clinics.FirstOrDefaultAsync(c => c.Id == id, ct) ?? throw ApiException.NotFound();
        var (place, phone, timezone, slug) = await ValidClinicFieldsAsync(request, clinic, ct);
        var before = new
        {
            nameAr = clinic.NameAr,
            nameEn = clinic.NameEn,
            slug = clinic.Slug,
            city = clinic.City,
            region = clinic.Region,
            phone = clinic.Phone,
            timezone = clinic.Timezone,
            addressAr = clinic.AddressAr,
            addressEn = clinic.AddressEn,
        };

        clinic.NameAr = request.NameAr!.Trim();
        clinic.NameEn = request.NameEn!.Trim();
        // A slug left empty keeps the short link the clinic already publishes; a new one has to be free.
        clinic.Slug = slug ?? clinic.Slug;
        clinic.Region = place.Governorate.NameEn;
        clinic.AddressAr = request.AddressAr!.Trim();
        clinic.AddressEn = request.AddressEn!.Trim();
        clinic.City = place.City.NameEn;
        clinic.GovernorateId = place.Governorate.Id;
        clinic.CityId = place.City.Id;
        clinic.Phone = phone;
        clinic.Latitude = request.Latitude;
        clinic.Longitude = request.Longitude;
        clinic.Timezone = timezone;

        audit.Add(await ActorAsync(ct), "clinic.updated", clinic.Id, new
        {
            before,
            after = new
            {
                nameAr = clinic.NameAr,
                nameEn = clinic.NameEn,
                slug = clinic.Slug,
                city = clinic.City,
                region = clinic.Region,
                phone = clinic.Phone,
                timezone = clinic.Timezone,
                addressAr = clinic.AddressAr,
                addressEn = clinic.AddressEn,
            },
        });
        await db.SaveChangesAsync(ct);
        return ClinicManagementService.ToDto(clinic, await IsDentalClinicAsync(clinic.Id, ct));
    }

    /// <summary>
    /// The fields a clinic is created or corrected with, checked against the platform's own lists. `existing` is the
    /// clinic being corrected: its own slug is not a clash with itself, and a form that leaves the time zone empty
    /// keeps the zone the clinic already answers in.
    /// </summary>
    private async Task<(PlacePair Place, string Phone, string Timezone, string? Slug)> ValidClinicFieldsAsync(
        CreateClinicDto request,
        Clinic? existing,
        CancellationToken ct)
    {
        // The clinic's governorate and city come from the platform's place list, not from free text: a town the list does
        // not have is added in the console first, so two spellings of one town can no longer split the patient search.
        var place = await places.ResolveAsync(request.GovernorateId, request.CityId, request.Region, request.City, ct);
        // The clinic's line is a phone number, not free text: "123" used to be accepted and then shown to patients.
        var phoneOk = PhoneNumber.TryNormalizeClinic(request.Phone, out var phone);
        // A clinic in Alexandria is not moved to the platform default by a form that did not carry its zone.
        var timezone = string.IsNullOrWhiteSpace(request.Timezone)
            ? existing?.Timezone ?? Clinic.DefaultTimezone
            : request.Timezone.Trim();
        // A slug the supervisor typed is theirs: if another clinic already has it, say so instead of publishing this
        // clinic under a different short link than the one typed (QA C-07). A slug derived from the name is made
        // unique instead, because nobody chose it.
        var requestedSlug = string.IsNullOrWhiteSpace(request.Slug) ? null : Slug.From(request.Slug, "clinic");
        var errors = new ValidationErrors()
            .Require(place is not null, "city", "Choose the clinic's governorate and city from the platform's list.")
            .RequireText(request.NameAr, "nameAr", 200)
            .RequireText(request.NameEn, "nameEn", 200)
            .RequireText(request.AddressAr, "addressAr", 500)
            .RequireText(request.AddressEn, "addressEn", 500)
            .Require(phoneOk, "phone", "Enter a valid Egyptian phone number, for example 0221234567 or 01012345678.")
            .Require(ClinicTime.IsValidZone(timezone), "timezone", "timezone must be a valid IANA time zone id.")
            .Require(request.Latitude is null or (>= -90 and <= 90), "latitude", "latitude must be between -90 and 90.")
            .Require(request.Longitude is null or (>= -180 and <= 180), "longitude", "longitude must be between -180 and 180.")
            .Require((request.Latitude is null) == (request.Longitude is null), "latitude", "latitude and longitude must be set together.");
        if (requestedSlug is not null
            && await db.Clinics.AnyAsync(c => c.Slug == requestedSlug && (existing == null || c.Id != existing.Id), ct))
        {
            errors.Add("slug", "Slug is already used by another clinic.");
        }

        errors.ThrowIfAny();
        return (place!, phone, timezone, requestedSlug);
    }

    public async Task<ClinicDto> SetClinicActiveAsync(Guid id, bool? isActive, CancellationToken ct)
    {
        new ValidationErrors().Require(isActive is not null, "isActive", "isActive is required.").ThrowIfAny();
        var clinic = await db.Clinics.FirstOrDefaultAsync(c => c.Id == id, ct) ?? throw ApiException.NotFound();
        var wasActive = clinic.IsActive;
        clinic.IsActive = isActive!.Value;
        // Hiding a clinic takes its doctors and its whole dashboard off the platform: that is a change to look back at.
        if (wasActive != clinic.IsActive)
        {
            audit.Add(
                await ActorAsync(ct),
                clinic.IsActive ? "clinic.activated" : "clinic.suspended",
                clinic.Id,
                new { from = wasActive, to = clinic.IsActive });
        }

        await db.SaveChangesAsync(ct);
        return ClinicManagementService.ToDto(clinic, await IsDentalClinicAsync(clinic.Id, ct));
    }

    public async Task<AdminUserDto> CreateUserAsync(Guid clinicId, CreateUserDto request, CancellationToken ct)
    {
        var clinic = await db.Clinics.FirstOrDefaultAsync(c => c.Id == clinicId, ct) ?? throw ApiException.NotFound();
        var errors = new ValidationErrors()
            .Require(request.Role is UserRole.Doctor or UserRole.ClinicStaff, "role", "role must be 'Doctor' or 'ClinicStaff'.")
            .RequireText(request.FullName, "fullName", 200);
        var phone = PhoneNumber.TryNormalize(request.Phone, out var normalized) ? normalized : null;
        errors.Require(phone is not null, "phone", "Enter a valid Egyptian mobile number, for example 01012345678.");
        if (request.Role == UserRole.Doctor)
        {
            errors.RequireText(request.NameAr, "nameAr", 200).RequireText(request.NameEn, "nameEn", 200);
            errors.Require(request.SpecialtyId is not null, "specialtyId", "specialtyId is required for doctors.");
        }

        errors.ThrowIfAny();

        if (request.Role == UserRole.Doctor && !await db.Specialties.AnyAsync(s => s.Id == request.SpecialtyId, ct))
        {
            throw ApiException.Validation("specialtyId", "Unknown specialty.");
        }

        var existing = await db.Users.FirstOrDefaultAsync(u => u.Phone == phone, ct);
        if (existing is not null)
        {
            return await AddExistingAsync(existing, clinic, request, ct);
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var user = new User { Phone = phone!, FullName = request.FullName!.Trim(), Role = request.Role!.Value, CreatedAt = now };
        db.Users.Add(user);

        Doctor? doctor = null;
        if (request.Role == UserRole.Doctor)
        {
            doctor = new Doctor
            {
                UserId = user.Id,
                ClinicId = clinic.Id,
                SpecialtyId = request.SpecialtyId!.Value,
                Slug = await UniqueSlugAsync(request.NameEn!, ct),
                NameAr = request.NameAr!.Trim(),
                NameEn = request.NameEn!.Trim(),
                IsPublished = false,
                CreatedAt = now,
            };
            db.Doctors.Add(doctor);
            db.Memberships.Add(new Membership { UserId = user.Id, ClinicId = clinic.Id, Role = UserRole.Doctor, IsClinicAdmin = request.IsAdmin == true, CreatedAt = now });
        }
        else
        {
            db.ClinicStaff.Add(new ClinicStaff { UserId = user.Id, ClinicId = clinic.Id, IsAdmin = request.IsAdmin == true });
            db.Memberships.Add(new Membership { UserId = user.Id, ClinicId = clinic.Id, Role = UserRole.ClinicStaff, IsClinicAdmin = request.IsAdmin == true, CreatedAt = now });
        }

        audit.Add(await ActorAsync(ct), "clinic.member.added", clinic.Id, new
        {
            userId = user.Id,
            role = user.Role.ToString(),
            isAdmin = request.IsAdmin == true,
            doctorId = doctor?.Id,
            existingAccount = false,
        });

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            throw new ApiException(ErrorCodes.PhoneInUse);
        }

        // The clinic's first doctor decides what kind of clinic it is: a new clinic starts without the dental chart, and
        // a dentist opens it. A clinic that already had a doctor keeps whatever it has (Ahmed, Dec 19, 2026).
        if (doctor is not null)
        {
            var firstDoctor = !await db.Doctors.AnyAsync(d => d.ClinicId == clinic.Id && d.Id != doctor.Id, ct);
            var chart = await db.ClinicFeatureOverrides
                .FirstOrDefaultAsync(o => o.ClinicId == clinic.Id && o.Key == FeatureKeys.DentalChart, ct);
            if (firstDoctor && chart is not null && !chart.Pinned && chart.Enabled != ReferenceData.IsDentalSpecialty(doctor.SpecialtyId))
            {
                chart.Enabled = ReferenceData.IsDentalSpecialty(doctor.SpecialtyId);
                chart.UpdatedAt = clock.GetUtcNow().UtcDateTime;
                await db.SaveChangesAsync(ct);
            }

            await overrides.RefreshAsync(ct);
        }

        return new AdminUserDto(user.Id, user.Phone, user.FullName, user.Role, user.IsActive, clinic.Id, doctor?.Id, request.IsAdmin == true, doctor?.SpecialtyId);
    }

    /// <summary>
    /// A phone that already has an account is a person the clinic is adding, not a duplicate: a doctor who also works at
    /// another clinic, or a staff member covering a second branch, keeps one account and gets a membership here. A phone
    /// that belongs to a patient, or to an account of the other kind, is still refused: a patient is not staff, and a
    /// doctor account is not a staff account, so neither is turned into one silently.
    /// </summary>
    private async Task<AdminUserDto> AddExistingAsync(User user, Clinic clinic, CreateUserDto request, CancellationToken ct)
    {
        if (user.Role != request.Role || !user.IsActive)
        {
            throw new ApiException(ErrorCodes.PhoneInUse);
        }

        if (await db.Memberships.AnyAsync(m => m.UserId == user.Id && m.ClinicId == clinic.Id, ct))
        {
            throw new ApiException(ErrorCodes.MembershipExists);
        }

        var now = clock.GetUtcNow().UtcDateTime;
        Doctor? doctor = null;
        if (request.Role == UserRole.Doctor)
        {
            doctor = new Doctor
            {
                UserId = user.Id,
                ClinicId = clinic.Id,
                SpecialtyId = request.SpecialtyId!.Value,
                Slug = await UniqueSlugAsync(request.NameEn!, ct),
                NameAr = request.NameAr!.Trim(),
                NameEn = request.NameEn!.Trim(),
                IsPublished = false,
                CreatedAt = now,
            };
            db.Doctors.Add(doctor);
            db.Memberships.Add(new Membership { UserId = user.Id, ClinicId = clinic.Id, Role = UserRole.Doctor, IsClinicAdmin = request.IsAdmin == true, CreatedAt = now });
        }
        else
        {
            db.ClinicStaff.Add(new ClinicStaff { UserId = user.Id, ClinicId = clinic.Id, IsAdmin = request.IsAdmin == true });
            db.Memberships.Add(new Membership { UserId = user.Id, ClinicId = clinic.Id, Role = UserRole.ClinicStaff, IsClinicAdmin = request.IsAdmin == true, CreatedAt = now });
        }

        audit.Add(await ActorAsync(ct), "clinic.member.added", clinic.Id, new
        {
            userId = user.Id,
            role = user.Role.ToString(),
            isAdmin = request.IsAdmin == true,
            doctorId = doctor?.Id,
            existingAccount = true,
        });

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            throw new ApiException(ErrorCodes.MembershipExists);
        }

        // The clinic's first doctor decides what kind of clinic it is: a new clinic starts without the dental chart, and
        // a dentist opens it. A clinic that already had a doctor keeps whatever it has (Ahmed, Dec 19, 2026).
        if (doctor is not null)
        {
            var firstDoctor = !await db.Doctors.AnyAsync(d => d.ClinicId == clinic.Id && d.Id != doctor.Id, ct);
            var chart = await db.ClinicFeatureOverrides
                .FirstOrDefaultAsync(o => o.ClinicId == clinic.Id && o.Key == FeatureKeys.DentalChart, ct);
            if (firstDoctor && chart is not null && !chart.Pinned && chart.Enabled != ReferenceData.IsDentalSpecialty(doctor.SpecialtyId))
            {
                chart.Enabled = ReferenceData.IsDentalSpecialty(doctor.SpecialtyId);
                chart.UpdatedAt = clock.GetUtcNow().UtcDateTime;
                await db.SaveChangesAsync(ct);
            }

            await overrides.RefreshAsync(ct);
        }

        return new AdminUserDto(user.Id, user.Phone, user.FullName, user.Role, user.IsActive, clinic.Id, doctor?.Id, request.IsAdmin == true, doctor?.SpecialtyId);
    }

    /// <summary>
    /// The one place a patient account becomes a doctor: the approval of a clinic request for a number that already books
    /// as a patient. Same user id and nothing moved, so the patient's bookings, family and medical file stay theirs, and the
    /// patient sessions the account already holds stay patient sessions (CS0). Only the approval path may call this; the
    /// console's own "add user" keeps refusing a patient number.
    /// </summary>
    public async Task<AdminUserDto> ConvertPatientToDoctorAsync(User user, Guid clinicId, CreateUserDto request, CancellationToken ct)
    {
        var clinic = await db.Clinics.FirstOrDefaultAsync(c => c.Id == clinicId, ct) ?? throw ApiException.NotFound();
        if (user.Role != UserRole.Patient || !user.IsActive)
        {
            throw new ApiException(ErrorCodes.PhoneInUse);
        }

        if (await db.Memberships.AnyAsync(m => m.UserId == user.Id && m.ClinicId == clinic.Id, ct))
        {
            throw new ApiException(ErrorCodes.MembershipExists);
        }

        var now = clock.GetUtcNow().UtcDateTime;
        user.Role = UserRole.Doctor;
        var doctor = new Doctor
        {
            UserId = user.Id,
            ClinicId = clinic.Id,
            SpecialtyId = request.SpecialtyId!.Value,
            Slug = await UniqueSlugAsync(request.NameEn!, ct),
            NameAr = request.NameAr!.Trim(),
            NameEn = request.NameEn!.Trim(),
            IsPublished = false,
            CreatedAt = now,
        };
        db.Doctors.Add(doctor);
        db.Memberships.Add(new Membership { UserId = user.Id, ClinicId = clinic.Id, Role = UserRole.Doctor, IsClinicAdmin = request.IsAdmin == true, CreatedAt = now });
        // Every session the account already holds becomes a patient session in the same transaction: a token issued before
        // this conversion carries Kind = Account, and its refresh would otherwise hand the app a doctor token.
        await db.RefreshTokens
            .Where(t => t.UserId == user.Id && t.Kind != SessionKind.Patient)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Kind, SessionKind.Patient), ct);
        audit.Add(await ActorAsync(ct), "clinic.member.converted", clinic.Id, new
        {
            userId = user.Id,
            doctorId = doctor.Id,
            from = nameof(UserRole.Patient),
            isAdmin = request.IsAdmin == true,
        });

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            throw new ApiException(ErrorCodes.PhoneInUse);
        }

        // A new clinic's first doctor decides what kind of clinic it is, exactly as the console's own create screens do.
        var chart = await db.ClinicFeatureOverrides
            .FirstOrDefaultAsync(o => o.ClinicId == clinic.Id && o.Key == FeatureKeys.DentalChart, ct);
        if (chart is not null && !chart.Pinned && chart.Enabled != ReferenceData.IsDentalSpecialty(doctor.SpecialtyId))
        {
            chart.Enabled = ReferenceData.IsDentalSpecialty(doctor.SpecialtyId);
            chart.UpdatedAt = clock.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync(ct);
        }

        return new AdminUserDto(user.Id, user.Phone, user.FullName, user.Role, user.IsActive, clinic.Id, doctor.Id, request.IsAdmin == true, doctor.SpecialtyId);
    }

    public async Task<AdminUserDto> SetUserActiveAsync(Guid id, bool? isActive, CancellationToken ct)
    {
        new ValidationErrors().Require(isActive is not null, "isActive", "isActive is required.").ThrowIfAny();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id, ct) ?? throw ApiException.NotFound();
        if (user.Id == current.Id && isActive == false)
        {
            throw ApiException.Validation("isActive", "You cannot deactivate your own account.");
        }

        var wasActive = user.IsActive;
        user.IsActive = isActive!.Value;
        if (!user.IsActive)
        {
            var now = clock.GetUtcNow().UtcDateTime;
            await db.RefreshTokens.Where(t => t.UserId == id && t.RevokedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), ct);
        }

        // An account that is switched off loses its sessions, so the row belongs to the platform, not to one clinic.
        if (wasActive != user.IsActive)
        {
            audit.Add(
                await ActorAsync(ct),
                user.IsActive ? "user.activated" : "user.deactivated",
                null,
                new { userId = user.Id, role = user.Role.ToString(), from = wasActive, to = user.IsActive });
        }

        await db.SaveChangesAsync(ct);
        var (clinicId, doctorId, isClinicAdmin) = await db.LoadScopeAsync(user, ct);
        // The console shows the specialty of the doctor it just added, so the row carries it like the create does.
        var specialtyId = doctorId is { } doctor
            ? await db.Doctors.Where(d => d.Id == doctor).Select(d => (Guid?)d.SpecialtyId).FirstOrDefaultAsync(ct)
            : null;
        return new AdminUserDto(user.Id, user.Phone, user.FullName, user.Role, user.IsActive, clinicId, doctorId, isClinicAdmin, specialtyId);
    }

    /// <summary>
    /// Promote or demote a clinic member as clinic admin. The flag lives on the membership, so it can be set on the doctor
    /// who owns the clinic as well as on a staff member; a patient is rejected.
    /// </summary>
    public async Task<AdminUserDto> SetStaffAdminAsync(Guid id, bool? isAdmin, Guid? clinicId, CancellationToken ct)
    {
        new ValidationErrors().Require(isAdmin is not null, "isAdmin", "isAdmin is required.").ThrowIfAny();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id, ct) ?? throw ApiException.NotFound();
        var staff = await db.ClinicStaff.FirstOrDefaultAsync(s => s.UserId == id, ct);
        var memberships = await db.Memberships.Where(m => m.UserId == id).ToListAsync(ct);
        if (user.Role is not (UserRole.ClinicStaff or UserRole.Doctor) || memberships.Count == 0)
        {
            throw ApiException.Validation("isAdmin", "Only a clinic member can be a clinic admin.");
        }

        // A person can hold a membership in more than one clinic, so the clinic the flag is about is named rather than
        // guessed: the oldest membership is not necessarily the one the console is looking at.
        var membership = clinicId is { } asked
            ? memberships.FirstOrDefault(m => m.ClinicId == asked)
            : staff is not null
                ? memberships.FirstOrDefault(m => m.ClinicId == staff.ClinicId)
                : memberships.Count == 1 ? memberships[0] : null;
        if (membership is null)
        {
            throw ApiException.Validation("clinicId", memberships.Count > 1
                ? "This person belongs to more than one clinic: send the clinicId the flag is about."
                : "This person does not belong to that clinic.");
        }

        var wasAdmin = membership.IsClinicAdmin;
        membership.IsClinicAdmin = isAdmin!.Value;
        if (staff is not null)
        {
            staff.IsAdmin = membership.IsClinicAdmin;
        }

        // The clinic admin holds the clinic's money permissions, so handing that over is written down by name.
        if (wasAdmin != membership.IsClinicAdmin)
        {
            audit.Add(
                await ActorAsync(ct),
                "clinic.admin.changed",
                membership.ClinicId,
                new { userId = user.Id, from = wasAdmin, to = membership.IsClinicAdmin });
        }

        await db.SaveChangesAsync(ct);

        // The console reads the doctor back from this answer, the way it does after a create and a deactivate: a null
        // doctorId and specialtyId here made the row it shows look like a member who is not a doctor (B20, Dec 23, 2026).
        var doctor = await db.Doctors.IgnoreQueryFilters().AsNoTracking()
            .Where(d => d.UserId == user.Id && d.ClinicId == membership.ClinicId)
            .Select(d => new { d.Id, d.SpecialtyId })
            .FirstOrDefaultAsync(ct);
        return new AdminUserDto(
            user.Id, user.Phone, user.FullName, user.Role, user.IsActive, membership.ClinicId,
            doctor?.Id, membership.IsClinicAdmin, doctor?.SpecialtyId);
    }

    /// <summary>
    /// Remove a person's membership of one clinic. The sessions that answered for that clinic end with it: their refresh
    /// tokens are revoked, so the next refresh cannot hand out a token for a clinic they no longer belong to.
    /// </summary>
    public async Task RemoveMembershipAsync(Guid userId, Guid clinicId, CancellationToken ct)
    {
        var membership = await db.Memberships.FirstOrDefaultAsync(m => m.UserId == userId && m.ClinicId == clinicId, ct)
            ?? throw ApiException.NotFound();

        // The membership row goes away, so this row is the only trace left of who was on the clinic and as what.
        audit.Add(await ActorAsync(ct), "clinic.member.removed", clinicId, new
        {
            userId,
            role = membership.Role.ToString(),
            isClinicAdmin = membership.IsClinicAdmin,
        });
        db.Memberships.Remove(membership);

        var now = clock.GetUtcNow().UtcDateTime;
        await db.RefreshTokens.Where(t => t.UserId == userId && t.ClinicId == clinicId && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), ct);
        await db.SaveChangesAsync(ct);
    }

    private async Task<string> UniqueClinicSlugAsync(string name, CancellationToken ct)
    {
        var baseSlug = Slug.From(name, "clinic");
        var slug = baseSlug;
        for (var n = 2; await db.Clinics.AnyAsync(c => c.Slug == slug, ct); n++)
        {
            slug = $"{baseSlug}-{n}";
        }

        return slug;
    }

    private async Task<string> UniqueSlugAsync(string nameEn, CancellationToken ct)
    {
        var baseSlug = Slug.From(nameEn);
        var slug = baseSlug;
        for (var n = 2; await db.Doctors.AnyAsync(d => d.Slug == slug, ct); n++)
        {
            slug = $"{baseSlug}-{n}";
        }

        return slug;
    }

    // A clinic works in a specialty through its doctors: one query for the page, one for a single clinic.
    private Task<bool> IsDentalClinicAsync(Guid clinicId, CancellationToken ct) =>
        db.Doctors.AnyAsync(
            d => d.ClinicId == clinicId
                && ReferenceData.DentalSpecialtyIds.Contains(d.SpecialtyId)
                && db.Memberships.Any(m => m.UserId == d.UserId && m.ClinicId == d.ClinicId),
            ct);

    private async Task<HashSet<Guid>> DentalClinicIdsAsync(CancellationToken ct) =>
        (await db.Doctors
            .Where(d => ReferenceData.DentalSpecialtyIds.Contains(d.SpecialtyId)
                && db.Memberships.Any(m => m.UserId == d.UserId && m.ClinicId == d.ClinicId))
            .Select(d => d.ClinicId)
            .Distinct()
            .ToListAsync(ct))
        .ToHashSet();
}
