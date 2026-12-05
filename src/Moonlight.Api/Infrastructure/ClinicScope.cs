namespace Moonlight.Api.Infrastructure;

/// <summary>
/// The clinic a request answers for. Every clinic-owned table carries a query filter that reads this scope: with a clinic
/// in it, only that clinic's rows exist for the query; with none, nothing is filtered.
/// <para>
/// Three states, and a caller says which one it means. <see cref="Enter"/> is for a staff or doctor request, which the
/// action filter sets from the token's clinicId claim. <see cref="CrossClinic"/> is for work that is deliberately
/// platform-wide: the background jobs and the platform admin console. Unset is the patient: they have no clinic of their
/// own, their rows are their own (filtered by patient id), and the routes that do have a clinic check it themselves.
/// </para>
/// </summary>
public sealed class ClinicScope
{
    public enum Mode
    {
        /// <summary>No clinic: a patient request, or work that has not asked for a clinic yet.</summary>
        Unset,

        /// <summary>One clinic: only its rows are visible.</summary>
        Clinic,

        /// <summary>Every clinic, on purpose: a job or the platform admin.</summary>
        CrossClinic,
    }

    public Mode Current { get; private set; } = Mode.Unset;

    /// <summary>The clinic rows are filtered to, or null when nothing is filtered.</summary>
    public Guid? ClinicId { get; private set; }

    /// <summary>Answers for one clinic from here on.</summary>
    public void Enter(Guid clinicId)
    {
        Current = Mode.Clinic;
        ClinicId = clinicId;
    }

    /// <summary>Says out loud that this work reads every clinic (a job or the platform admin console).</summary>
    public void CrossClinic()
    {
        Current = Mode.CrossClinic;
        ClinicId = null;
    }

    /// <summary>Answers for one clinic until the scope is disposed (a job looping over the clinics it serves).</summary>
    public IDisposable EnterScoped(Guid clinicId)
    {
        var previous = (Current, ClinicId);
        Enter(clinicId);
        return new Restore(this, previous);
    }

    private sealed class Restore(ClinicScope scope, (Mode Mode, Guid? ClinicId) previous) : IDisposable
    {
        public void Dispose()
        {
            scope.Current = previous.Mode;
            scope.ClinicId = previous.ClinicId;
        }
    }
}
