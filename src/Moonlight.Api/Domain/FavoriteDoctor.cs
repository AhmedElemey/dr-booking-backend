namespace Moonlight.Api.Domain;

/// <summary>
/// A doctor a patient keeps at hand. The favourite belongs to the patient's account, not to a clinic, because a doctor
/// is a platform-wide person: the same heart follows him wherever he works. The pair is unique, so saving the same
/// doctor twice is one row rather than an error, and the row is kept when the doctor stops being published - the list
/// simply stops showing him.
/// </summary>
public class FavoriteDoctor
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid PatientUserId { get; set; }

    public User? Patient { get; set; }

    public Guid DoctorId { get; set; }

    public Doctor? Doctor { get; set; }

    public DateTime CreatedAt { get; set; }
}
