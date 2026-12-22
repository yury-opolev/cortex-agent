using System.Security.Cryptography;
using System.Text;

namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>
/// Mutual authentication of the Bridge and cortex-dialog before any audio or message is exchanged, so a process that
/// took the loopback port gets neither the microphone nor a turn dispatched. Both prove the per-install secret with
/// HMAC-SHA256 over fresh nonces; the role in the MAC input stops a proof from being reflected back.
/// Mirrors <c>cortex_dialog/auth.py</c>.
/// </summary>
internal static class DialogHandshake
{
    private const int KeyBytes = 32;
    private const int NonceBytes = 32;

    /// <summary>How long the sidecar has to prove the key.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Null once both sides proved the key; otherwise the reason (<c>no-key</c>, <c>timeout</c>, <c>closed</c>,
    /// <c>bad-proof</c>) and the connection is rejected.
    /// </summary>
    public static async Task<string?> AuthenticateAsync(IDialogSocket socket, string? keyHex, TimeProvider time, CancellationToken ct)
    {
        var failure = await ExchangeAsync(socket, keyHex, time, ct).ConfigureAwait(false);
        if (failure is not null)
        {
            await socket.RejectAsync(ct).ConfigureAwait(false);
        }

        return failure;
    }

    private static async Task<string?> ExchangeAsync(IDialogSocket socket, string? keyHex, TimeProvider time, CancellationToken ct)
    {
        if (ParseKey(keyHex) is not { } key)
        {
            return "no-key";
        }

        using var deadline = new CancellationTokenSource(Timeout, time);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            var nonceB = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(NonceBytes));
            await SendAsync(socket, new AuthHelloMessage(nonceB), limit.Token).ConfigureAwait(false);
            if (await socket.ReceiveAsync(limit.Token).ConfigureAwait(false) is not { } frame)
            {
                return "closed";
            }

            if (!frame.IsText
                || DialogClient.Parse(frame.Data.Span) is not AuthProofMessage { NonceS: { Length: NonceBytes * 2 } nonceS, MacS: { } macS }
                || !Matches(Proof(key, "sidecar", nonceB, nonceS), macS))
            {
                return "bad-proof";
            }

            await SendAsync(socket, new AuthProofMessage { MacB = Proof(key, "bridge", nonceS, nonceB) }, limit.Token).ConfigureAwait(false);
            return null;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return "timeout";
        }
    }

    private static Task SendAsync(IDialogSocket socket, DialogMessage message, CancellationToken ct)
        => socket.SendAsync(DialogFrame.Json(DialogClient.Serialize(message)), ct);

    private static byte[]? ParseKey(string? keyHex)
    {
        if (keyHex is not { Length: KeyBytes * 2 } || !keyHex.All(char.IsAsciiHexDigit))
        {
            return null;
        }

        return Convert.FromHexString(keyHex);
    }

    private static string Proof(byte[] key, string role, string first, string second)
        => Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{role}|{first}|{second}")));

    private static bool Matches(string expected, string actual)
        => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(actual));
}
