using System.Net;
using Cortex.Contained.Speech.Stt;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Speech.Tests.Stt;

public sealed class RemoteSpeechToTextFaultTests
{
    private static RemoteSpeechToText Make(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder,
        ISpeechSidecarFaultListener listener,
        TimeSpan? timeout = null)
    {
        var http = new HttpClient(new DelegateHandler(responder))
        {
            BaseAddress = new Uri("http://localhost:5300"),
            Timeout = timeout ?? TimeSpan.FromSeconds(30),
        };
        return new RemoteSpeechToText(http, NullLoggerFactory.Instance, listener);
    }

    private static Task<HttpResponseMessage> Hang(HttpRequestMessage _, CancellationToken ct)
        => Task.Delay(Timeout.Infinite, ct).ContinueWith<HttpResponseMessage>(_ => throw new InvalidOperationException(), ct);

    [Fact]
    public async Task HttpClientTimeout_IsReportedAsTimeoutFault()
    {
        var listener = new TypedFaultRecorder();
        var sut = Make(Hang, listener, TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sut.TranscribeAsync([1, 2]));

        Assert.Equal((SpeechSidecar.Stt, "/v1/transcribe", SpeechSidecarFaultKind.Timeout), Assert.Single(listener.Faults));
    }

    [Fact]
    public async Task ConnectionFailure_IsReportedAsTransportFault()
    {
        var listener = new TypedFaultRecorder();
        var sut = Make((_, _) => throw new HttpRequestException("refused"), listener);

        await Assert.ThrowsAsync<HttpRequestException>(() => sut.TranscribeDetailedAsync([1, 2], null));

        Assert.Equal(SpeechSidecarFaultKind.Transport, Assert.Single(listener.Faults).Kind);
    }

    [Fact]
    public async Task CallerCancellation_IsNeverASidecarFault()
    {
        var listener = new TypedFaultRecorder();
        var sut = Make(Hang, listener);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sut.TranscribeAsync([1, 2], cts.Token));

        Assert.Empty(listener.Faults);
        Assert.Empty(listener.StatusFaults);
        Assert.Empty(listener.Successes);
    }

    [Fact]
    public async Task ServerError_StillReportsStatusCode()
    {
        var listener = new TypedFaultRecorder();
        var sut = Make((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)), listener);

        await sut.TranscribeAsync([1, 2]);

        Assert.Equal(500, Assert.Single(listener.StatusFaults));
    }

    [Fact]
    public async Task LegacyListener_ReceivesTypedFaultsAsServerStatusCodes()
    {
        var listener = new LegacyFaultRecorder();
        var sut = Make((_, _) => throw new HttpRequestException("refused"), listener);

        await Assert.ThrowsAsync<HttpRequestException>(() => sut.TranscribeAsync([1, 2]));

        Assert.InRange(Assert.Single(listener.StatusCodes), 500, 599);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PcmOverTheSidecarLimit_IsRejectedBeforeSendingAndIsNotASidecarFault(bool detailed)
    {
        var listener = new TypedFaultRecorder();
        var sends = 0;
        var sut = Make((_, _) =>
        {
            sends++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestEntityTooLarge));
        }, listener);
        var tooBig = new byte[RemoteSpeechToText.MaxPcmBytes + 1];

        await Assert.ThrowsAsync<ArgumentException>(() => detailed
            ? sut.TranscribeDetailedAsync(tooBig, null)
            : sut.TranscribeAsync(tooBig));

        Assert.Equal(0, sends);
        Assert.Empty(listener.Faults);
        Assert.Empty(listener.StatusFaults);
        Assert.Empty(listener.Successes);
    }

    [Fact]
    public async Task PcmExactlyAtTheLimit_IsStillSent()
    {
        var sends = 0;
        var sut = Make((_, _) =>
        {
            sends++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        }, new TypedFaultRecorder());

        Assert.Null(await sut.TranscribeAsync(new byte[RemoteSpeechToText.MaxPcmBytes]));

        Assert.Equal(1, sends);
    }
}
