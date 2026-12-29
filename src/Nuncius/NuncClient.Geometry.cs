using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Torquetum.Nuncius;

/// <summary>A validated Collection and the exact publication that owns it.</summary>
internal sealed record GeometryDelivery(GeometryCollection Collection, string Route, EntityTagHeaderValue Revision);

internal static partial class NuncClient
{
    private const string AsterismRoute = ApiPrefix + "/asterism";

    private sealed record ReceiptResponse(Guid RequestId, string State, ReceiptResult? Result);
    private sealed record ReceiptResult(int HttpStatus, string? Id, CollectionDiagnostic? Error);

    internal static async Task SendGeometryAsync(ProjectSession project, ulong documentId, string id,
        GeometryCollection collection, Guid requestId, ProjectAccess? previousAccess, CancellationToken cancellation)
    {
        var route = ExchangeRoute("inputs", id);
        if (collection.GeometryCount == 0)
            throw new NuncConnectionException("Connect a collection that contains geometry.");

        var access = await project.AccessAsync(documentId, cancellation).ConfigureAwait(false);
        // A different grant has no receipt history for this request.
        if (previousAccess != null && !ReferenceEquals(previousAccess, access))
            throw new NuncConnectionException("The original send grant has expired. Press Send to start a new delivery.");
        if (collection.Utf8.Length > access.Status.MaxBodyBytes)
            throw new NuncConnectionException(ErrorMessage("CONTENT_TOO_LARGE"));
        var version = collection.Payload.GetProperty("schemaVersion").GetString()!;
        if (!(access.Status.CollectionVersions?.Contains(version) ?? (version == "0.0"))
            || (access.Status.Kinds is { } kinds && !collection.Kinds.IsSubsetOf(kinds)))
            throw new NuncConnectionException($"This project cannot receive the geometry in this V{version} collection.");

        var receiptPath = $"{ApiPrefix}/requests/{requestId:D}";
        try
        {
            if (previousAccess == null)
                await PublishAsync(cancellation).ConfigureAwait(false);

            // A write can complete after this client stops waiting. On retry, look up its receipt first.
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            wait.CancelAfter(TimeSpan.FromSeconds(15));
            var canResend = previousAccess != null;
            while (true)
            {
                using var request = access.Request(HttpMethod.Get, receiptPath);
                using var response = await SendForStatusAsync(request, HttpStatusCode.OK, wait.Token,
                    canResend ? HttpStatusCode.NotFound : null).ConfigureAwait(false);
                canResend = false;
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    // A missing receipt on the first retry allows one resend with the same ID and bytes.
                    await PublishAsync(wait.Token).ConfigureAwait(false);
                    continue;
                }

                var receipt = await ReadJsonAsync<ReceiptResponse>(response, wait.Token).ConfigureAwait(false);
                if (receipt.RequestId != requestId) throw new JsonException();
                if (receipt.State == "committed" && receipt.Result is { HttpStatus: 200 } committed && committed.Id == id)
                    return;
                if (receipt.State == "rejected" && receipt.Result is { HttpStatus: >= 400 and < 600 } rejected
                    && rejected.Error != null) throw ErrorException(rejected.Error, (HttpStatusCode)rejected.HttpStatus);
                if (receipt.State != "pending" || receipt.Result != null) throw new JsonException();

                var retryDelay = (RetryAfter(response) ?? DateTimeOffset.UtcNow) - DateTimeOffset.UtcNow;
                await Task.Delay(retryDelay > TimeSpan.FromSeconds(1) ? retryDelay : TimeSpan.FromSeconds(1), wait.Token)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception failure) when (!cancellation.IsCancellationRequested && failure is
            OperationCanceledException or HttpRequestException or JsonException or NuncConnectionException { Code: "BRIDGE_UNAVAILABLE" })
        {
            throw new NuncConnectionException("Send is unconfirmed. Press Send again to check this delivery.", unconfirmedAccess: access);
        }

        async Task PublishAsync(CancellationToken token)
        {
            using var request = access.Request(HttpMethod.Put, route);
            request.Content = new ReadOnlyMemoryContent(collection.Utf8);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Headers.Add("X-Tor-Request-Id", requestId.ToString("D"));
            using var response = await SendForStatusAsync(request, HttpStatusCode.Accepted, token).ConfigureAwait(false);
            if (response.Headers.Location?.OriginalString != receiptPath) throw new JsonException();
        }
    }

    internal static async Task<GeometryDelivery> ReadGeometryAsync(ProjectSession project, ulong documentId,
        string id, CancellationToken cancellation)
    {
        var route = ExchangeRoute("outputs", id);
        var access = await project.AccessAsync(documentId, cancellation).ConfigureAwait(false);
        using var request = access.Request(HttpMethod.Get, route);
        using var response = await SendForStatusAsync(request, HttpStatusCode.OK, cancellation).ConfigureAwait(false);
        // Preserve the strong revision tag alongside the validated Collection for acknowledgement.
        if (response.Headers.ETag is not { IsWeak: false } revision || revision.Tag == "*") throw new JsonException();
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellation).ConfigureAwait(false);
        return new GeometryDelivery(GeometryCollection.FromUtf8(bytes), route, revision);
    }

    /// <summary>Releases this version after the component owns the Collection.</summary>
    internal static async Task AcknowledgeAsync(ProjectSession project, ulong documentId, GeometryDelivery delivery,
        CancellationToken cancellation)
    {
        var access = await project.AccessAsync(documentId, cancellation).ConfigureAwait(false);
        using var request = access.Request(HttpMethod.Delete, delivery.Route);
        request.Headers.IfMatch.Add(delivery.Revision);
        // A newer publication means this version is already gone.
        using var response = await SendForStatusAsync(request, HttpStatusCode.NoContent, cancellation,
            HttpStatusCode.PreconditionFailed).ConfigureAwait(false);
    }

    private static string ExchangeRoute(string direction, string id)
    {
        if (id.Length == 0 || id.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '-' or '_')))
            throw new NuncConnectionException("ID accepts letters, numbers, hyphens and underscores.");
        return $"{AsterismRoute}/{direction}/{id}";
    }
}
