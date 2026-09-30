using System.Net;
using System.Text;
using ForgeMission.Conversations.Contracts;

namespace ForgeMission.Runner.Conversations;

/// <summary>Why a command body could not be read — a fixed category for logs, never body text.</summary>
public enum ConversationBodyReadFailure
{
    NoMember,
    Status,
    Transport,
    Timeout,
    SizeMismatch,
    HashMismatch,
}

/// <summary>A command body could not be read. The consumer abandons the command for retry; after
/// the broker's last delivery the dead-letter handler records Error + Failed (Phase 54 B10).</summary>
public sealed class ConversationBodyReadException(ConversationBodyReadFailure failure, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public ConversationBodyReadFailure Failure { get; } = failure;
}

/// <summary>
/// Reads a command's bodies from the Conversation Host (Phase 54 B10): <c>GET
/// /conversations/{id}/bodies/{bodyId}</c> on the Host's internal ingress, as the command's member
/// in <see cref="ConversationMemberHeader.Name"/>, exactly as ForgeAPI calls the Host. The bytes must
/// match the reference's size and SHA-256. Every failure is a <see cref="ConversationBodyReadException"/>;
/// there are no client-side retries — broker redelivery is the retry.
/// </summary>
public sealed class ConversationHostBodyReader(HttpClient http)
{
    /// <summary>Per request. A body is at most 4 MiB on an internal hop; the message lock is renewed
    /// for 5 minutes, so a stalled read is abandoned long before the lock is at risk.</summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The client for <paramref name="hostBaseUrl"/>: pooled connections are recycled so a
    /// long-lived singleton follows DNS changes.</summary>
    public static HttpClient CreateClient(Uri hostBaseUrl) =>
        new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        {
            BaseAddress = hostBaseUrl,
            Timeout = RequestTimeout,
        };

    public async Task<string> ReadAsync(Guid conversationId, Guid? memberId, ConversationBodyReference reference, CancellationToken ct)
    {
        if (memberId is not { } member || member == Guid.Empty)
            throw new ConversationBodyReadException(ConversationBodyReadFailure.NoMember,
                "The command carries no member to read its bodies as.");

        var bytes = await FetchAsync(conversationId, member, reference.BodyId, ct);
        Verify(reference, bytes);
        return Encoding.UTF8.GetString(bytes);
    }

    private async Task<byte[]> FetchAsync(Guid conversationId, Guid member, Guid bodyId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ConversationBodies.Route(conversationId, bodyId));
        request.Headers.Add(ConversationMemberHeader.Name, member.ToString("D"));
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new ConversationBodyReadException(ConversationBodyReadFailure.Status,
                    $"The Conversation Host answered {(int)response.StatusCode} for body {bodyId:N}.");
            return await response.Content.ReadAsByteArrayAsync(ct);
        }
        catch (HttpRequestException exception)
        {
            throw new ConversationBodyReadException(ConversationBodyReadFailure.Transport,
                $"Body {bodyId:N} could not be read from the Conversation Host.", exception);
        }
        catch (TaskCanceledException exception) when (!ct.IsCancellationRequested)
        {
            throw new ConversationBodyReadException(ConversationBodyReadFailure.Timeout,
                $"Body {bodyId:N} was not read within {RequestTimeout.TotalSeconds:0} s.", exception);
        }
    }

    private static void Verify(ConversationBodyReference reference, byte[] bytes)
    {
        if (bytes.Length != reference.Utf8Bytes)
            throw new ConversationBodyReadException(ConversationBodyReadFailure.SizeMismatch,
                $"Body {reference.BodyId:N} is {bytes.Length} bytes; its reference says {reference.Utf8Bytes}.");
        if (!string.Equals(ConversationBodies.Sha256Hex(bytes), reference.Sha256, StringComparison.Ordinal))
            throw new ConversationBodyReadException(ConversationBodyReadFailure.HashMismatch,
                $"Body {reference.BodyId:N} does not match its reference's SHA-256.");
    }
}
