using Moonlight.Api.Common;

namespace Moonlight.Tests;

// One normalization for every route that takes a number (the owner's finding on the test build, 29 Dec 2026): the same
// mobile written as +20…, 0020… or 01…, and carrying the spaces, dashes and invisible marks a pasted number arrives with,
// is one number and lands on the one account it already has.
public class PhoneNumberShapeTests
{
    [Theory]
    [InlineData("+201012345678")]
    [InlineData("00201012345678")]
    [InlineData("01012345678")]
    [InlineData("201012345678")]
    [InlineData("+20 101 234 5678")]
    // A non-breaking space and a non-breaking hyphen: what a number pasted out of WhatsApp or a spreadsheet carries.
    [InlineData("+20\u00a01012345678")]
    [InlineData("+20\u20111012345678")]
    [InlineData("010\u00a01234\u00a05678")]
    // The invisible marks an Arabic screen puts around a number, on either side.
    [InlineData("\u200f+201012345678\u200e")]
    [InlineData("\u200e01012345678\u200f")]
    [InlineData("(010) 1234-5678")]
    [InlineData("+20–1012345678")]
    // Arabic-Indic and Persian digits are the same number as Latin ones (B9, Dec 23, 2026).
    [InlineData("٠١٠١٢٣٤٥٦٧٨")]
    [InlineData("۰۱۰۱۲۳۴۵۶۷۸")]
    public void Every_shape_of_one_number_is_that_number(string input)
    {
        Assert.True(PhoneNumber.TryNormalize(input, out var e164), $"{input} was refused");
        Assert.Equal("+201012345678", e164);
    }

    [Theory]
    [InlineData("123")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("+20101234567")]
    [InlineData("+2010123456789")]
    [InlineData("+441234567890")]
    [InlineData("+20101234567a")]
    public void A_number_that_is_not_an_Egyptian_mobile_is_refused(string input) =>
        Assert.False(PhoneNumber.TryNormalize(input, out _));

    // The syndicate number and the other digits-only fields read the same cleaned text, so a dash or a mark cannot reach
    // them either.
    [Fact]
    public void A_digits_only_field_loses_the_spaces_the_dashes_and_the_marks_too()
    {
        Assert.Equal("123456789", PhoneNumber.LatinDigits(" 123\u00a0456\u2011789 "));
        Assert.Equal("123456789", PhoneNumber.LatinDigits("\u200f123-456-789\u200e"));
    }
}
