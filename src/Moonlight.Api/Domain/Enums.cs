namespace Moonlight.Api.Domain;

public enum UserRole
{
    Patient,
    Doctor,
    ClinicStaff,
    PlatformAdmin,
}

public enum SlotStatus
{
    Open,
    Reserved,
    Blocked,
}

public enum AppointmentStatus
{
    // A patient booking waits for the clinic to approve it before it is Confirmed.
    Pending,
    Confirmed,
    Cancelled,
    Completed,
    NoShow,

    // Live queue: the patient announced themselves at the clinic; the visit is with the doctor now.
    CheckedIn,
    InProgress,
}

public enum CancelledBy
{
    Patient,
    Clinic,
}

public enum DevicePlatform
{
    Ios,
    Android,
}

// Why a patient did not turn up, picked by the desk when a visit is closed as a no-show. Stored by name like the other
// enums; the clients own the Arabic and English labels.
public enum NoShowReason
{
    Forgot,
    Emergency,
    Transport,
    Cost,
    RefusedTreatment,
    Other,
}
