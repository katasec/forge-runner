using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Azure.Core;
using Azure.Identity;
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
/// /conversations/{id}/bodies/{bodyId}</c> on the Host's internal ingress, with a workload token and
/// the command's member in <see cref="ConversationMemberHeader.Name"/>. The bytes must
/// match the reference's size and SHA-256. Every failure is a <see cref="ConversationBodyReadException"/>;
/// there are no client-side retries — broker redelivery is the retry.
/// </summary>
public sealed class ConversationHostBodyReader(HttpClient http, TokenCredential credential, Guid audience)
{
    private readonly TokenRequestContext _tokenContext = new([$"api://{audience:D}/.default"]);

    /// <summary>Per request. A body is at most 4 MiB on an internal hop; the message lock is renewed
    /// for 5 minutes, so a stalled read is abandoned long before the lock is at risk.</summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The client for <paramref name="hostBaseUrl"/>: pooled connections are recycled so a
    /// long-lived singleton follows DNS changes.</summary>
    public static HttpClient CreateClient(Uri hostBaseUrl) =>
        new(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AllowAutoRedirect = false,
            UseCookies = false,
        })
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

    public async Task<byte[]> ReadContentAsync(Guid conversationId, Guid? memberId,
        MissionContentReference reference, CancellationToken ct)
    {
        if (memberId is not { } member || member == Guid.Empty)
            throw new ConversationBodyReadException(ConversationBodyReadFailure.NoMember, "The command carries no content member.");
        if (reference.ByteLength < 0 || reference.ByteLength > MissionContentLimits.MaxContentBytes)
            throw new ConversationBodyReadException(ConversationBodyReadFailure.SizeMismatch, "Content exceeds its fixed size bound.");
        var bytes = await FetchAsync(conversationId, member, reference.ContentId, ct, reference);
        if (bytes.LongLength != reference.ByteLength)
            throw new ConversationBodyReadException(ConversationBodyReadFailure.SizeMismatch, "Content length does not match.");
        if (ConversationBodies.Sha256Hex(bytes) != reference.Sha256)
            throw new ConversationBodyReadException(ConversationBodyReadFailure.HashMismatch, "Content SHA-256 does not match.");
        return bytes;
    }

    private async Task<byte[]> FetchAsync(Guid conversationId, Guid member, Guid bodyId, CancellationToken ct,
        MissionContentReference? content = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(RequestTimeout);
        var route = content is null ? ConversationBodies.Route(conversationId, bodyId)
            : $"/conversations/{conversationId:D}/contents/{bodyId:D}";
        using var request = new HttpRequestMessage(HttpMethod.Get, route);
        request.Headers.Add(ConversationMemberHeader.Name, member.ToString("D"));
        try
        {
            var token = await credential.GetTokenAsync(_tokenContext, deadline.Token);
            if (string.IsNullOrWhiteSpace(token.Token))
                throw new AuthenticationFailedException("The workload credential did not return an access token.");

            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new ConversationBodyReadException(ConversationBodyReadFailure.Status,
                    $"The Conversation Host answered {(int)response.StatusCode} for body {bodyId:N}.");
            if (content is null) return await response.Content.ReadAsByteArrayAsync(deadline.Token);
            VerifyContentHeaders(response, content);
            return await ReadBoundedContentAsync(response.Content, content.ByteLength, deadline.Token);
        }
        catch (AuthenticationFailedException)
        {
            throw new ConversationBodyReadException(ConversationBodyReadFailure.Transport,
                "The Conversation Host workload credential is unavailable.");
        }
        catch (HttpRequestException exception)
        {
            throw new ConversationBodyReadException(ConversationBodyReadFailure.Transport,
                $"Body {bodyId:N} could not be read from the Conversation Host.", exception);
        }
        catch (IOException exception) when (content is not null)
        {
            throw new ConversationBodyReadException(ConversationBodyReadFailure.Transport, "Content stream could not be read.", exception);
        }
        catch (OperationCanceledException exception) when (!ct.IsCancellationRequested)
        {
            throw new ConversationBodyReadException(ConversationBodyReadFailure.Timeout,
                $"Body {bodyId:N} was not read within {RequestTimeout.TotalSeconds:0} s.", exception);
        }
    }

    private static void VerifyContentHeaders(HttpResponseMessage response, MissionContentReference reference)
    {
        if (response.Content.Headers.ContentLength != reference.ByteLength)
            throw new ConversationBodyReadException(ConversationBodyReadFailure.SizeMismatch, "Content length header does not match.");
        if (!System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(reference.ContentType, out var expectedType) ||
            !expectedType.Equals(response.Content.Headers.ContentType) ||
            response.Headers.ETag?.Tag != $"\"sha256:{reference.Sha256}\"" ||
            !response.Headers.TryGetValues("X-Forge-Content-Id", out var ids) || !ids.SequenceEqual([reference.ContentId.ToString("D")]) ||
            !response.Headers.TryGetValues("X-Forge-Content-Sha256", out var hashes) || !hashes.SequenceEqual([reference.Sha256]))
            throw new ConversationBodyReadException(ConversationBodyReadFailure.HashMismatch, "Content descriptor headers do not match.");
    }

    private static async Task<byte[]> ReadBoundedContentAsync(HttpContent content, long length, CancellationToken ct)
    {
        await using var source = await content.ReadAsStreamAsync(ct);
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) != 0)
        {
            if (output.Length + read > length)
                throw new ConversationBodyReadException(ConversationBodyReadFailure.SizeMismatch, "Content exceeds its declared length.");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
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
