using Microsoft.EntityFrameworkCore;

using Npgsql;

namespace Moonlight.Api.Common;

public static class DbErrors
{
    public static bool IsUniqueViolation(this DbUpdateException ex, string? constraint = null) =>
        ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pg
        && (constraint is null || pg.ConstraintName == constraint);

    public static bool IsExclusionViolation(this DbUpdateException ex) =>
        ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.ExclusionViolation };

    // The database telling a booking that somebody else got there first. A booking that loses the race normally sees the
    // conditional `UPDATE slots ... WHERE status = 'Open'` change no rows, but under load the same conflict can also surface
    // as a unique violation on the active-slot index, an exclusion violation, a serialization failure, a deadlock, or a lock
    // that could not be taken in time. To the caller they all mean the same thing: the slot is gone.
    public static bool IsBookingConflict(this Exception ex)
    {
        var pg = ex as PostgresException ?? ex.InnerException as PostgresException;
        return pg?.SqlState switch
        {
            PostgresErrorCodes.UniqueViolation => pg.ConstraintName == "ux_appointments_active_slot",
            PostgresErrorCodes.ExclusionViolation => true,
            PostgresErrorCodes.SerializationFailure => true,
            PostgresErrorCodes.DeadlockDetected => true,
            PostgresErrorCodes.LockNotAvailable => true,
            _ => false,
        };
    }

    // Serialization failures and deadlocks do not always mean the slot is taken: the database aborted this transaction
    // and the same work may well succeed on a second try. One retry is made before the booking answers 409.
    public static bool IsRetryableConflict(this Exception ex)
    {
        var pg = ex as PostgresException ?? ex.InnerException as PostgresException;
        return pg?.SqlState is PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected;
    }
}
