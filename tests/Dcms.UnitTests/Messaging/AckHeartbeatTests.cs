using Dcms.Shared.Messaging;
using Microsoft.Extensions.Logging.Abstractions;
using NATS.Client.JetStream;
using NSubstitute;

namespace Dcms.UnitTests.Messaging;

public sealed class AckHeartbeatTests
{
    [Fact]
    public async Task A_failed_beat_does_not_stop_the_next_ones()
    {
        var msg = Substitute.For<INatsJSMsg<string>>();
        var beats = 0;
        msg.AckProgressAsync(Arg.Any<AckOpts?>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            // The first beat fails, as during a NATS reconnect; every later one must still be sent.
            return Interlocked.Increment(ref beats) == 1
                ? ValueTask.FromException(new InvalidOperationException("reconnecting"))
                : ValueTask.CompletedTask;
        });

        await using (AckHeartbeat.Start(msg, TimeSpan.FromMilliseconds(20), NullLogger.Instance))
        {
            for (var deadline = DateTime.UtcNow.AddSeconds(5); Volatile.Read(ref beats) < 3 && DateTime.UtcNow < deadline;)
            {
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }
        }

        beats.Should().BeGreaterThanOrEqualTo(3);
    }
}
