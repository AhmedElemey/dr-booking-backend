using Moonlight.Api.Common;

namespace Moonlight.Tests;

// The characters a pasted number carries are not part of the number (the owner's finding on the test build, 29 Dec 2026):
// a non-breaking space, a thin space, a dash that is not the ASCII hyphen, and the invisible right-to-left and
// left-to-right marks an Arabic screen puts around a number. None of them may change the number the normalizer reads.
// This says nothing about which shapes of a number are accepted: the shapes below are the same mobile, and the +20… form
// and the 0020… form are left exactly as they were.
public class PhoneNumberShapeTests
{
    [Theory]
    [InlineData("01012345678")]
    [InlineData("010 1234 5678")]
    // A non-breaking space and a thin space: what a number pasted out of WhatsApp or a spreadsheet carries.
    [InlineData("010\u00a01234\u00a05678")]
    [InlineData("010\u20091234\u20095678")]
    // A non-breaking hyphen, an en dash and an em dash instead of the ASCII one.
    [InlineData("010\u20111234\u20115678")]
    [InlineData("010\u20131234\u20135678")]
    [InlineData("010\u20141234\u20145678")]
    // The invisible marks an Arabic screen puts around a number, on either side.
    [InlineData("\u200f01012345678\u200e")]
    [InlineData("\u200e010 1234 5678\u200f")]
    [InlineData("\u061c01012345678\u061c")]
    [InlineData("(010) 1234-5678")]
    // Arabic-Indic and Persian digits are the same number as Latin ones (B9, Dec 23, 2026).
    [InlineData("٠١٠١٢٣٤٥٦٧٨")]
    [InlineData("۰۱۰۱۲۳۴۵۶۷۸")]
    public void The_characters_a_pasted_number_carries_do_not_change_the_number(string input)
    {
        Assert.True(PhoneNumber.TryNormalize(input, out var e164), $"{input} was refused");
        Assert.Equal("+201012345678", e164);
    }

    [Theory]
    [InlineData("123")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("0101234567")]
    [InlineData("010123456789")]
    [InlineData("+441234567890")]
    [InlineData("0101234567a")]
    public void A_number_that_is_not_an_Egyptian_mobile_is_refused(string input) =>
        Assert.False(PhoneNumber.TryNormalize(input, out _));

    // The syndicate number and the other digits-only fields read the same cleaned text, so a space, a dash or a mark
    // cannot reach them either.
    [Fact]
    public void A_digits_only_field_loses_the_spaces_the_dashes_and_the_marks_too()
    {
        Assert.Equal("123456789", PhoneNumber.LatinDigits(" 123\u00a0456\u2011789 "));
        Assert.Equal("123456789", PhoneNumber.LatinDigits("\u200f123-456-789\u200e"));
    }
}
