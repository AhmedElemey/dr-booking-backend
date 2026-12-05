namespace Moonlight.Tests;

// Online payment and deposits are closed for the whole platform (FeatureKeys.ForcedOff) until a clinic gets its own
// Paymob account. The code they cover stays in the tree for when it comes back, so the tests are skipped with this
// reason instead of being deleted or weakened.
internal static class PlatformPaymentOff
{
    public const string Reason = "online payments and deposits are off platform-wide until each clinic has its own Paymob account";
}
