using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace SrvSurvey.net
{
    internal sealed class EddnTransport : IDisposable
    {
        internal const int MaximumPayloadBytes = 1024 * 1024;
        internal const int MaximumUncompressedPayloadBytes = 10 * 1024 * 1024;
        internal const int MaximumResponseDetailBytes = 2048;
        internal static readonly TimeSpan TimelyStationMaxAge = TimeSpan.FromMinutes(55);
        private const string liveSchemaPrefix = "https://eddn.edcd.io/schemas/";

        private static readonly TimeSpan defaultRequestTimeout = TimeSpan.FromSeconds(20);
        private static readonly Uri defaultEndpoint =
            new("https://eddn.edcd.io:4430/upload/");
        private static readonly JsonSerializerSettings wireSerializerSettings = new()
        {
            Formatting = Formatting.None,
            DateTimeZoneHandling = DateTimeZoneHandling.Utc,
        };

        // Frontier's known unlabeled beta builds (from EliteDangerousCore / eddn-validator GEN-014B).
        // 4.4.0.0 r330116/r0 is intentionally excluded because Frontier reused it for a live release.
        private static readonly HashSet<(string version, string build)> knownBetaBuilds = new()
        {
            ("4.4.1.0", "r332668/r0"),
            ("4.4.0.0", "r329880/r0"),
            ("4.3.3.0", "r327080/r0"),
            ("4.3.1.0", "r324270/r0"),
            ("4.3.0.0", "r321601/r0"),
            ("4.2.1.0", "r319022/r0"),
            ("4.1.3.0", "r316037/r0"),
            ("4.0.0.1903", "r308286/r0"),
        };

        // Station inventory snapshots are only produced while docked and go stale rapidly.
        // Exploration, travel, and nav-route schemas are never expired so delayed/offline
        // exploration reports remain durable.
        private static readonly HashSet<string> timelyStationSchemas = new(StringComparer.Ordinal)
        {
            "https://eddn.edcd.io/schemas/commodity/3",
            "https://eddn.edcd.io/schemas/outfitting/2",
            "https://eddn.edcd.io/schemas/outfitting/3",
            "https://eddn.edcd.io/schemas/shipyard/2",
            "https://eddn.edcd.io/schemas/fcmaterials_journal/1",
        };

        private readonly HttpClient client;
        private readonly Uri endpoint;
        private readonly bool ownsClient;

        internal EddnTransport(
            HttpClient? client = null,
            Uri? endpoint = null,
            string? userAgent = null)
        {
            ownsClient = client == null;
            this.client = client ?? createClient(userAgent ?? "SrvSurvey");
            this.endpoint = endpoint ?? defaultEndpoint;
            validateEndpoint(this.endpoint);
        }

        internal static EddnQueuedMessage prepare(
            JObject message,
            string schemaRef,
            UploadPayloadHeader header,
            DateTimeOffset? capturedAt = null)
        {
            ArgumentNullException.ThrowIfNull(message);
            ArgumentException.ThrowIfNullOrWhiteSpace(schemaRef);
            ArgumentNullException.ThrowIfNull(header);

            var liveSchemaRef = schemaRef.Trim();
            if (!isLiveSchemaReference(liveSchemaRef))
            {
                throw new ArgumentException(
                    "EDDN uploads require a live EDDN schema reference.",
                    nameof(schemaRef));
            }

            var created = capturedAt ?? DateTimeOffset.UtcNow;

            return new EddnQueuedMessage
            {
                id = Guid.NewGuid(),
                created = created,
                nextAttempt = created,
                schemaRef = liveSchemaRef,
                header = header.clone(),
                message = new JObject(message),
            };
        }

        internal static string createUploaderId(string commander)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(commander);
            var normalized = commander.Trim().ToLowerInvariant();
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        }

        internal static bool isLiveSchemaReference(string? schemaRef)
        {
            if (string.IsNullOrWhiteSpace(schemaRef)) return false;
            var trimmed = schemaRef.Trim();
            return trimmed.StartsWith(liveSchemaPrefix, StringComparison.Ordinal)
                && trimmed.Length > liveSchemaPrefix.Length
                && !trimmed.EndsWith("/test", StringComparison.OrdinalIgnoreCase)
                && !trimmed.Contains("/test/", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool isBetaOrAlphaGameClient(string? gameVersion, string? gameBuild)
        {
            var version = gameVersion?.Trim() ?? string.Empty;
            var build = gameBuild?.Trim() ?? string.Empty;
            if (version.Contains("beta", StringComparison.OrdinalIgnoreCase)
                || version.Contains("alpha", StringComparison.OrdinalIgnoreCase)
                || build.Contains("beta", StringComparison.OrdinalIgnoreCase)
                || build.Contains("alpha", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return version.Length > 0
                && build.Length > 0
                && knownBetaBuilds.Contains((version, build));
        }

        internal static bool isLegacyGameClient(string? gameVersion)
        {
            if (string.IsNullOrWhiteSpace(gameVersion)) return false;
            var trimmed = gameVersion.TrimStart();
            return trimmed.StartsWith("3.", StringComparison.Ordinal)
                || trimmed.StartsWith("CAPI-Legacy-", StringComparison.Ordinal);
        }

        internal static bool isTimelyStationSchema(string? schemaRef)
        {
            return !string.IsNullOrWhiteSpace(schemaRef)
                && timelyStationSchemas.Contains(schemaRef.Trim());
        }

        internal async Task<EddnUploadResult> upload(
            JObject message,
            string schemaRef,
            UploadPayloadHeader header,
            CancellationToken cancellationToken = default)
        {
            return await upload(
                prepare(message, schemaRef, header),
                cancellationToken).ConfigureAwait(false);
        }

        internal async Task<EddnUploadResult> upload(
            EddnQueuedMessage queued,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(queued);

            var liveSchemaRef = queued.schemaRef?.Trim() ?? string.Empty;
            if (!isLiveSchemaReference(liveSchemaRef))
            {
                return EddnUploadResult.skipped(
                    liveSchemaRef,
                    "non-live or test EDDN schema references are not uploaded to live EDDN");
            }

            queued.schemaRef = liveSchemaRef;
            if (isBetaOrAlphaGameClient(queued.header.gameversion, queued.header.gamebuild))
            {
                return EddnUploadResult.skipped(
                    queued.schemaRef,
                    "beta or alpha game client data is not uploaded to live EDDN");
            }

            var payload = JsonConvert.SerializeObject(
                queued.toPayload(),
                wireSerializerSettings);
            var payloadBytes = Encoding.UTF8.GetBytes(payload);
            if (payloadBytes.Length > MaximumUncompressedPayloadBytes)
            {
                return EddnUploadResult.skipped(
                    queued.schemaRef,
                    $"the encoded message exceeded {MaximumUncompressedPayloadBytes:N0} uncompressed bytes");
            }

            var compressed = compress(payloadBytes);
            if (compressed.Length > MaximumPayloadBytes)
            {
                return EddnUploadResult.skipped(
                    queued.schemaRef,
                    $"the compressed message exceeded {MaximumPayloadBytes:N0} bytes");
            }

            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                endpoint)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new ByteArrayContent(compressed),
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json")
            {
                CharSet = "utf-8",
            };
            request.Content.Headers.ContentEncoding.Add("gzip");

            // Apply one deadline across both headers and bounded error-body reading.
            var timeout = client.Timeout > TimeSpan.Zero && client.Timeout < Timeout.InfiniteTimeSpan
                ? client.Timeout
                : defaultRequestTimeout;
            using var requestDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            requestDeadline.CancelAfter(timeout);

            using var response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                requestDeadline.Token).ConfigureAwait(false);
            var detail = string.Empty;
            if (!response.IsSuccessStatusCode)
            {
                try
                {
                    detail = await readBoundedResponse(response.Content, requestDeadline.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (
                    !cancellationToken.IsCancellationRequested
                    && ex is IOException or HttpRequestException or OperationCanceledException)
                {
                    // Preserve the HTTP status code so permanent rejections (400/413/426) are not retried.
                }
            }

            return new EddnUploadResult(
                queued.schemaRef,
                response.StatusCode,
                response.ReasonPhrase ?? string.Empty,
                detail,
                null);
        }

        private static byte[] compress(byte[] payload)
        {
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
                gzip.Write(payload);
            return output.ToArray();
        }

        private static HttpClient createClient(string userAgent)
        {
            var client = new HttpClient
            {
                Timeout = defaultRequestTimeout,
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
            return client;
        }

        private static async Task<string> readBoundedResponse(
            HttpContent content,
            CancellationToken cancellationToken)
        {
            using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var buffer = new byte[MaximumResponseDetailBytes];
            var total = 0;
            while (total < buffer.Length)
            {
                var read = await stream.ReadAsync(
                    buffer.AsMemory(total, buffer.Length - total),
                    cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                total += read;
            }

            return Encoding.UTF8.GetString(buffer, 0, total);
        }

        private static void validateEndpoint(Uri endpoint)
        {
            ArgumentNullException.ThrowIfNull(endpoint);
            if (!endpoint.IsAbsoluteUri
                || endpoint.Scheme != Uri.UriSchemeHttps)
            {
                throw new ArgumentException(
                    "The EDDN live endpoint must be an absolute HTTPS URI.",
                    nameof(endpoint));
            }
        }

        public void Dispose()
        {
            if (ownsClient) client.Dispose();
        }
    }

    internal sealed record EddnUploadResult(
        string schemaRef,
        HttpStatusCode? statusCode,
        string reasonPhrase,
        string responseDetail,
        string? skipReason)
    {
        internal bool isSuccess => statusCode is >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices;

        internal bool isRetryable => skipReason == null
            && !isSuccess
            && statusCode is not (
                HttpStatusCode.BadRequest
                or HttpStatusCode.RequestEntityTooLarge
                or HttpStatusCode.UpgradeRequired);

        internal static EddnUploadResult skipped(
            string schemaRef,
            string reason)
        {
            return new EddnUploadResult(
                schemaRef,
                null,
                string.Empty,
                string.Empty,
                reason);
        }
    }

    internal sealed class EddnQueuedMessage
    {
        public Guid id;
        public DateTimeOffset created;
        public DateTimeOffset nextAttempt;
        public int attempts;
        public string schemaRef = string.Empty;
        public UploadPayloadHeader header = new();
        public JObject message = new();

        internal JObject toPayload()
        {
            return new JObject
            {
                ["$schemaRef"] = schemaRef,
                ["header"] = JObject.FromObject(header),
                ["message"] = new JObject(message),
            };
        }
    }

    internal sealed class UploadPayloadHeader
    {
        public string uploaderID = string.Empty;
        public string softwareName = "SrvSurvey";
        public string softwareVersion = string.Empty;
        public string gameversion = string.Empty;
        public string gamebuild = string.Empty;

        public UploadPayloadHeader() { }

        internal UploadPayloadHeader(
            string uploaderID,
            string? gameVersion,
            string? gameBuild,
            string softwareVersion)
        {
            this.uploaderID = uploaderID;
            this.gameversion = gameVersion ?? string.Empty;
            this.gamebuild = gameBuild ?? string.Empty;
            this.softwareVersion = softwareVersion;
        }

        internal UploadPayloadHeader clone()
        {
            return new UploadPayloadHeader(
                uploaderID,
                gameversion,
                gamebuild,
                softwareVersion)
            {
                softwareName = softwareName,
            };
        }
    }
}
