using Moonlight.Api.Common;
using Moonlight.Api.Domain;

namespace Moonlight.Api.Features.Payments;

/// <summary>The fixed booking deposit a clinic asks for: the clinic's own amount, else the config default.</summary>
// A deposit is only ever charged through an online checkout, and online payment is off for the whole platform (see
// FeatureKeys.ForcedOff). So no booking asks for a deposit: the patient pays at the clinic. The column, the deposit
// payment kind and this method stay in place for when a clinic gets its own Paymob account, which is why the shape of
// the call did not change.
public static class DepositPolicy
{
    public static decimal AmountFor(Clinic? clinic, ClinicConfig config)
    {
        _ = clinic;
        _ = config;
        return 0m;
    }
}
