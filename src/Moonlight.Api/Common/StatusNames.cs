using Moonlight.Api.Domain;

namespace Moonlight.Api.Common;

/// <summary>
/// The Arabic name of a status, for the refusals that name the status they met. The words are the dashboard's own, so
/// the sentence and the screen beside it say the same thing.
/// </summary>
public static class StatusNames
{
    public static string InArabic(this AppointmentStatus status) => status switch
    {
        AppointmentStatus.Pending => "بانتظار التأكيد",
        AppointmentStatus.Confirmed => "مؤكد",
        AppointmentStatus.Cancelled => "ملغي",
        AppointmentStatus.Completed => "مكتمل",
        AppointmentStatus.NoShow => "لم يحضر",
        AppointmentStatus.CheckedIn => "وصل العيادة",
        AppointmentStatus.InProgress => "مع الطبيب",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "A status without an Arabic name."),
    };

    public static string InArabic(this PaymentStatus status) => status switch
    {
        PaymentStatus.Pending => "قيد الانتظار",
        PaymentStatus.Paid => "مدفوعة",
        PaymentStatus.Failed => "فشلت",
        PaymentStatus.Refunded => "مستردة",
        PaymentStatus.Cancelled => "ملغاة",
        PaymentStatus.Refunding => "قيد الاسترداد",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "A status without an Arabic name."),
    };

    public static string InArabic(this WaitingListStatus status) => status switch
    {
        WaitingListStatus.Waiting => "في الانتظار",
        WaitingListStatus.Notified => "تم الإشعار",
        WaitingListStatus.Booked => "تم الحجز",
        WaitingListStatus.Cancelled => "ملغى",
        WaitingListStatus.Expired => "منتهي",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "A status without an Arabic name."),
    };
}
