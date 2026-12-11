using Microsoft.Extensions.Logging;

using Moonlight.Api.Infrastructure.Sms;

namespace Moonlight.Tests;

// The stub sender writes the message to the log. The login code inside it is the account, so the line keeps everything
// except the first four digits of a six-digit code and the phone number.
public class LoggingSmsSenderTests
{
    private sealed class Captured : ILogger<LoggingSmsSender>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception));
    }

    [Fact]
    public async Task The_code_is_masked_and_the_phone_is_masked_too()
    {
        var logger = new Captured();

        await new LoggingSmsSender(logger).SendAsync("+201000000066", "رمز التحقق الخاص بك في سمايل كير: 483920 / Your Smile Care code: 483920");

        var line = Assert.Single(logger.Lines);
        Assert.DoesNotContain("483920", line);
        Assert.Contains("****20", line);
        Assert.DoesNotContain("+201000000066", line);
        // Everything around the code is still there, so the line is still useful when something goes wrong.
        Assert.Contains("Smile Care code", line);
    }

    [Fact]
    public async Task A_message_without_a_code_is_left_alone()
    {
        var logger = new Captured();

        await new LoggingSmsSender(logger).SendAsync("+201000000066", "Your appointment is tomorrow at 10:00.");

        var line = Assert.Single(logger.Lines);
        Assert.Contains("Your appointment is tomorrow at 10:00.", line);
    }
}
