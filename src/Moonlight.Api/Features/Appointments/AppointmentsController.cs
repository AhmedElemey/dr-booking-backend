using System.Net.Mime;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;

namespace Moonlight.Api.Features.Appointments;

[ApiController]
[Route("api/v1/appointments")]
[Authorize(Roles = Roles.Patient)]
[Produces(MediaTypeNames.Application.Json)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status401Unauthorized)]
[ProducesResponseType(typeof(ApiProblem), StatusCodes.Status403Forbidden)]
public class AppointmentsController(AppointmentService appointments) : ControllerBase
{
    /// <summary>Book an open slot. The appointment is Confirmed immediately and the slot becomes Reserved.</summary>
    /// <remarks>Errors: SLOT_TAKEN (someone else holds the slot), SLOT_IN_PAST (the slot's time has passed), SLOT_UNAVAILABLE (inside the lead time), BOOKING_LIMIT (with <c>reason</c>: clinicLimit, accountLimit or sameDoctorDay), 404 for a slot that is not visible. A booking with <c>mode</c> Video while the clinic's videoConsultation switch is off is 403 FEATURE_DISABLED (with <c>feature</c>), never an in-person booking.</remarks>
    [HttpPost]
    [ProducesResponseType(typeof(AppointmentDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Book(BookAppointmentDto request, CancellationToken ct)
    {
        var created = await appointments.PatientBookAsync(request, ct);
        return Created($"/api/v1/appointments/{created.Id}", created);
    }

    /// <summary>The caller's own appointments, <c>scope=upcoming</c> (default) or <c>past</c>, optionally narrowed to one <c>status</c>, paged.</summary>
    /// <remarks>A status the API does not know is refused with 400 <c>VALIDATION_FAILED</c> rather than ignored, and a status the scope cannot hold (Cancelled among upcoming) answers empty. The dashboard list takes the same parameter.</remarks>
    [HttpGet]
    [ProducesResponseType(typeof(PagedResult<AppointmentDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    public Task<PagedResult<AppointmentDto>> List(string? scope, AppointmentStatus? status, int? page, int? pageSize, CancellationToken ct) =>
        appointments.PatientListAsync(scope, status, PageRequest.Create(page, pageSize), ct);

    /// <summary>One of the caller's own appointments.</summary>
    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(AppointmentDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    public Task<AppointmentDto> Get(Guid id, CancellationToken ct) => appointments.GetPatientAsync(id, ct);

    /// <summary>Cancel an appointment until the cancel window before it starts. Frees the slot immediately.</summary>
    [HttpPost("{id:guid}/cancel")]
    [ProducesResponseType(typeof(AppointmentDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public Task<AppointmentDto> Cancel(Guid id, CancelAppointmentDto? request, CancellationToken ct) =>
        appointments.PatientCancelAsync(id, request?.Reason, ct);

    /// <summary>Move an appointment to another open slot of the same doctor (cancel window applies).</summary>
    /// <remarks>A slot of another doctor is 409 SLOT_OTHER_DOCTOR, not a field error.</remarks>
    [HttpPost("{id:guid}/reschedule")]
    [ProducesResponseType(typeof(AppointmentDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiProblem), StatusCodes.Status409Conflict)]
    public Task<AppointmentDto> Reschedule(Guid id, RescheduleAppointmentDto request, CancellationToken ct) =>
        appointments.PatientRescheduleAsync(id, request, ct);
}
