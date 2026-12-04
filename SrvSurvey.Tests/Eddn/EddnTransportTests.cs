using Newtonsoft.Json.Linq;
using SrvSurvey.net;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace SrvSurvey.Tests.Eddn;

public sealed class EddnTransportTests
{
    private static CancellationToken ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task UploadUsesGzipExactHttp11LiveSchemasAndNoAuthentication()
    {
        RecordedRequest? recorded = null;
        var transport = createTransport(async request =>
        {
            recorded = await record(request);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var result = await transport.upload(
            message(),
            "https://eddn.edcd.io/schemas/dockinggranted/1",
            header(),
            ct);

        Assert.True(result.isSuccess);
        Assert.NotNull(recorded);
        Assert.Equal("https://live.example.test/upload/", recorded.uri.ToString());
        Assert.Equal(HttpVersion.Version11, recorded.version);
        Assert.Equal(HttpVersionPolicy.RequestVersionExact, recorded.versionPolicy);
        Assert.Equal(HttpMethod.Post, recorded.method);
        Assert.StartsWith("application/json", recorded.contentType);
        Assert.Equal("gzip", recorded.contentEncoding);
        Assert.Null(recorded.authorization);

        var payload = JObject.Parse(recorded.content);
        Assert.Equal(
            "https://eddn.edcd.io/schemas/dockinggranted/1",
            payload.Value<string>("$schemaRef"));
        var payloadHeader = Assert.IsType<JObject>(payload["header"]);
        Assert.Equal("Test Cmdr", payloadHeader.Value<string>("uploaderID"));
        Assert.Equal("SrvSurvey", payloadHeader.Value<string>("softwareName"));
        Assert.Equal("4.1.2.3", payloadHeader.Value<string>("gameversion"));
        Assert.Equal("r123/r0 ", payloadHeader.Value<string>("gamebuild"));
        Assert.Null(payloadHeader["gameVersion"]);
    }

    [Fact]
    public void CreateUploaderIdHashesCommanderNameDeterministically()
    {
        var first = EddnTransport.createUploaderId("Test Cmdr");
        var normalized = EddnTransport.createUploaderId("  test cmdr  ");
        var other = EddnTransport.createUploaderId("Other Cmdr");

        Assert.Equal(64, first.Length);
        Assert.Equal(first, normalized);
        Assert.NotEqual(first, other);
        Assert.DoesNotContain("test", first, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("https://eddn.edcd.io/schemas/dockinggranted/1/test")]
    [InlineData("https://eddn.edcd.io/schemas/dockinggranted/1/TEST")]
    [InlineData("https://eddn.edcd.io/schemas/dockinggranted/1/test/test")]
    public async Task TestSchemaReferencesAreSkippedWithoutUploadingToLiveEndpoint(string testSchemaRef)
    {
        var calls = 0;
        var transport = createTransport(_ =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        var queued = EddnTransport.prepare(
            message(),
            "https://eddn.edcd.io/schemas/dockinggranted/1",
            header());
        queued.schemaRef = testSchemaRef;

        var result = await transport.upload(queued, ct);

        Assert.Equal(0, calls);
        Assert.False(result.isSuccess);
        Assert.False(result.isRetryable);
        Assert.NotNull(result.skipReason);
    }

    [Theory]
    [InlineData("https://eddn.edcd.io/schemas/dockinggranted/1", true)]
    [InlineData("  https://eddn.edcd.io/schemas/dockinggranted/1  ", true)]
    [InlineData("https://eddn.edcd.io/schemas/dockinggranted/1/test", false)]
    [InlineData("https://eddn.edcd.io/schemas/dockinggranted/1/TEST", false)]
    [InlineData("https://eddn.edcd.io/schemas/dockinggranted/1/test/test", false)]
    [InlineData("https://eddn.edcd.io/schemas/", false)]
    [InlineData("https://example.test/schemas/dockinggranted/1", false)]
    public void SchemaPolicyAcceptsOnlyLiveEddnSchemaReferences(
        string schemaRef,
        bool expectedLive)
    {
        Assert.Equal(
            expectedLive,
            EddnTransport.isLiveSchemaReference(schemaRef));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadGateway, true)]
    [InlineData(HttpStatusCode.BadRequest, false)]
    [InlineData(HttpStatusCode.UpgradeRequired, false)]
    public async Task StalledErrorResponseBodyPreservesHttpStatusUnderRequestDeadline(
        HttpStatusCode statusCode,
        bool expectedRetryable)
    {
        using var client = new HttpClient(new StubHandler(_ => Task.FromResult(
            new HttpResponseMessage(statusCode)
            {
                Content = new StreamContent(new StallingStream()),
            })))
        {
            Timeout = TimeSpan.FromMilliseconds(50),
        };
        using var transport = new EddnTransport(
            client,
            new Uri("https://live.example.test/upload/"));

        var result = await transport.upload(
            message(),
            "https://eddn.edcd.io/schemas/dockinggranted/1",
            header(),
            ct);

        Assert.False(result.isSuccess);
        Assert.Equal(statusCode, result.statusCode);
        Assert.Equal(expectedRetryable, result.isRetryable);
        Assert.Equal(string.Empty, result.responseDetail);
    }

    [Fact]
    public async Task FailingErrorResponseBodyStillRespectsPermanentRejectionStatus()
    {
        using var transport = createTransport(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StreamContent(new FaultingStream()),
            }));

        var result = await transport.upload(
            message(),
            "https://eddn.edcd.io/schemas/dockinggranted/1",
            header(),
            ct);

        Assert.False(result.isSuccess);
        Assert.Equal(HttpStatusCode.BadRequest, result.statusCode);
        Assert.False(result.isRetryable);
        Assert.Equal(string.Empty, result.responseDetail);
    }

    [Fact]
    public async Task CallerCancellationDuringErrorBodyReadPropagates()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));
        using var client = new HttpClient(new StubHandler(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StreamContent(new StallingStream()),
            })))
        {
            Timeout = TimeSpan.FromSeconds(5),
        };
        using var transport = new EddnTransport(
            client,
            new Uri("https://live.example.test/upload/"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            transport.upload(
                message(),
                "https://eddn.edcd.io/schemas/dockinggranted/1",
                header(),
                cts.Token));
    }

    [Fact]
    public void PrepareUsesSingleTimestampAndRejectsTestSchemas()
    {
        var capturedAt = DateTimeOffset.Parse("2026-11-10T12:00:00Z");
        var queued = EddnTransport.prepare(
            message(),
            "https://eddn.edcd.io/schemas/dockinggranted/1",
            header(),
            capturedAt);

        Assert.Equal(capturedAt, queued.created);
        Assert.Equal(capturedAt, queued.nextAttempt);
        Assert.Equal("https://eddn.edcd.io/schemas/dockinggranted/1", queued.schemaRef);

        Assert.Throws<ArgumentException>(() => EddnTransport.prepare(
            message(),
            "https://eddn.edcd.io/schemas/dockinggranted/1/test",
            header(),
            capturedAt));
    }

    [Fact]
    public async Task OversizedUncompressedPayloadIsSkippedWithoutARequest()
    {
        var calls = 0;
        var transport = createTransport(_ =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        var oversized = message();
        oversized["detail"] = new string('x', EddnTransport.MaximumUncompressedPayloadBytes);

        var result = await transport.upload(
            oversized,
            "https://eddn.edcd.io/schemas/dockinggranted/1",
            header(),
            ct);

        Assert.Equal(0, calls);
        Assert.False(result.isSuccess);
        Assert.Null(result.statusCode);
        Assert.Contains("uncompressed", result.skipReason);
    }

    [Fact]
    public async Task OversizedCompressedPayloadIsSkippedWithoutARequest()
    {
        var calls = 0;
        var transport = createTransport(_ =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        var oversized = message();
        oversized["detail"] = Convert.ToBase64String(
            RandomNumberGenerator.GetBytes(EddnTransport.MaximumPayloadBytes + 64_000));

        var result = await transport.upload(
            oversized,
            "https://eddn.edcd.io/schemas/dockinggranted/1",
            header(),
            ct);

        Assert.Equal(0, calls);
        Assert.False(result.isSuccess);
        Assert.Null(result.statusCode);
        Assert.Contains("compressed", result.skipReason);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, false)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, false)]
    [InlineData(HttpStatusCode.UpgradeRequired, false)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    public async Task RetryClassificationMatchesTheGatewayContract(
        HttpStatusCode statusCode,
        bool expectedRetryable)
    {
        var transport = createTransport(_ => Task.FromResult(
            new HttpResponseMessage(statusCode)));

        var result = await transport.upload(
            message(),
            "https://eddn.edcd.io/schemas/dockinggranted/1",
            header(),
            ct);

        Assert.Equal(expectedRetryable, result.isRetryable);
    }

    [Fact]
    public async Task FailureResponseDetailIsBounded()
    {
        var transport = createTransport(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent(new string('x', 10_000)),
            }));

        var result = await transport.upload(
            message(),
            "https://eddn.edcd.io/schemas/dockinggranted/1",
            header(),
            ct);

        Assert.False(result.isSuccess);
        Assert.Equal(HttpStatusCode.BadRequest, result.statusCode);
        Assert.Equal(EddnTransport.MaximumResponseDetailBytes, result.responseDetail.Length);
    }

    internal static EddnTransport createTransport(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> response)
    {
        return new EddnTransport(
            new HttpClient(new StubHandler(response)),
            new Uri("https://live.example.test/upload/"));
    }

    internal static UploadPayloadHeader header()
    {
        return new UploadPayloadHeader(
            "Test Cmdr",
            "4.1.2.3",
            "r123/r0 ",
            "2.0.95.0");
    }

    internal static JObject message()
    {
        return JObject.Parse(
            """
            {"timestamp":"2026-07-28T12:00:00Z","event":"DockingGranted","MarketID":3228342528,"StationName":"Test Port"}
            """);
    }

    [Fact]
    public async Task BetaHeaderIsSkippedWithoutSendingToLiveEndpoint()
    {
        var calls = 0;
        using var transport = createTransport(_ =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        var result = await transport.upload(
            message(),
            "https://eddn.edcd.io/schemas/dockinggranted/1",
            new UploadPayloadHeader("Test Cmdr", "4.4.1.0", "r332668/r0 ", "2.0.95.0"),
            ct);

        Assert.Equal(0, calls);
        Assert.False(result.isSuccess);
        Assert.False(result.isRetryable);
        Assert.NotNull(result.skipReason);
    }

    [Fact]
    public async Task WireSerializationNormalizesDateTimeTimestampsToUtc()
    {
        RecordedRequest? recorded = null;
        using var transport = createTransport(async request =>
        {
            recorded = await record(request);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var offsetMessage = JObject.Parse(
            """
            {"timestamp":"2026-07-28T12:00:00+00:00","event":"DockingGranted","MarketID":3228342528,"StationName":"Test Port"}
            """);

        var result = await transport.upload(
            offsetMessage,
            "https://eddn.edcd.io/schemas/dockinggranted/1",
            header(),
            ct);

        Assert.True(result.isSuccess);
        Assert.Contains("\"timestamp\":\"2026-07-28T12:00:00Z\"", recorded!.content);
    }

    private static async Task<RecordedRequest> record(HttpRequestMessage request)
    {
        var compressed = await request.Content!.ReadAsByteArrayAsync(ct);
        using var input = new MemoryStream(compressed);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        return new RecordedRequest(
            request.Method,
            request.RequestUri!,
            request.Version,
            request.VersionPolicy,
            request.Content.Headers.ContentType?.ToString() ?? string.Empty,
            string.Join(',', request.Content.Headers.ContentEncoding),
            request.Headers.Authorization?.ToString(),
            await reader.ReadToEndAsync(ct));
    }

    private sealed record RecordedRequest(
        HttpMethod method,
        Uri uri,
        Version version,
        HttpVersionPolicy versionPolicy,
        string contentType,
        string contentEncoding,
        string? authorization,
        string content);

    private sealed class StubHandler(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> response)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return response(request);
        }
    }

    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private sealed class FaultingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("connection reset");
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new IOException("connection reset"));
    }
}
