using System.Net;
using System.Text;

namespace RevAI.IntegrationTests;

/// <summary>
/// Unit tests for the native <see cref="RevAIClient.TranscribeAsync"/> surface
/// (and the MEAI adapter delegating to it) over a fake HTTP transport.
/// No live Rev.ai calls are made.
/// </summary>
[TestClass]
public class TranscriptionNativeTests
{
    private sealed class FakeHandler(
        Func<HttpRequestMessage, string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(string Method, string Path, string? ContentType, string Body, string? Authorization)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            Requests.Add((
                request.Method.Method,
                request.RequestUri!.AbsolutePath,
                request.Content?.Headers.ContentType?.ToString(),
                body,
                request.Headers.Authorization?.ToString()));
            return respond(request, body);
        }
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private const string TranscriptJson = """
        {"monologues":[
          {"speaker":0,"elements":[
            {"type":"text","value":"Hello","ts":0.0,"end_ts":0.5,"confidence":0.99},
            {"type":"punct","value":" "},
            {"type":"text","value":"world","ts":0.6,"end_ts":1.0,"confidence":0.98},
            {"type":"punct","value":"."}]},
          {"speaker":1,"elements":[
            {"type":"punct","value":" "},
            {"type":"text","value":"Again","ts":1.2,"end_ts":1.6,"confidence":0.97},
            {"type":"punct","value":"."}]}]}
        """;

    private static RevAIClient CreateClient(FakeHandler handler) =>
        new("test-api-key", new HttpClient(handler));

    [TestMethod]
    public async Task TranscribeAsyncMultipartUploadPollsAndMapsResult()
    {
        var handler = new FakeHandler((request, _) => (request.Method.Method, request.RequestUri!.AbsolutePath) switch
        {
            ("POST", "/speechtotext/v1/jobs") =>
                Json("""{"id":"job-123","status":"in_progress"}"""),
            ("GET", "/speechtotext/v1/jobs/job-123") =>
                Json("""{"id":"job-123","status":"transcribed","duration_seconds":12.5}"""),
            ("GET", "/speechtotext/v1/jobs/job-123/transcript") =>
                Json(TranscriptJson),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var client = CreateClient(handler);
        using var audio = new MemoryStream(Encoding.UTF8.GetBytes("fake-audio-bytes"));

        var result = await client.TranscribeAsync(
            audio, new RevAITranscriptionOptions { Language = "en" });

        result.Text.Should().Be("Hello world. Again.");
        result.ResponseId.Should().Be("job-123");
        result.StartTime.Should().Be(TimeSpan.Zero);
        result.EndTime.Should().Be(TimeSpan.FromSeconds(12.5));
        result.Job.Id.Should().Be("job-123");
        result.Job.Status.Should().Be(TranscriptionJobStatus.Transcribed);
        result.Transcript.Monologues.Should().HaveCount(2);
        result.Transcript.Monologues![0].Elements![0].Value.Should().Be("Hello");

        handler.Requests.Should().HaveCount(3);
        var submit = handler.Requests[0];
        submit.Method.Should().Be("POST");
        submit.Path.Should().Be("/speechtotext/v1/jobs");
        submit.ContentType.Should().StartWith("multipart/form-data");
        submit.Authorization.Should().Be("Bearer test-api-key");
        submit.Body.Should().Contain("name=media");
        submit.Body.Should().Contain("filename=audio.mp3");
        submit.Body.Should().Contain("Content-Type: audio/mpeg");
        submit.Body.Should().Contain("fake-audio-bytes");
        submit.Body.Should().Contain("name=options");
        submit.Body.Should().Contain("""{"language":"en"}""");
        handler.Requests[1].Path.Should().Be("/speechtotext/v1/jobs/job-123");
        handler.Requests[2].Path.Should().Be("/speechtotext/v1/jobs/job-123/transcript");
    }

    [TestMethod]
    public async Task TranscribeAsyncMediaUrlSubmitsJsonWithoutUpload()
    {
        var handler = new FakeHandler((request, _) => (request.Method.Method, request.RequestUri!.AbsolutePath) switch
        {
            ("POST", "/speechtotext/v1/jobs") =>
                Json("""{"id":"job-url","status":"transcribed","duration_seconds":3}"""),
            ("GET", "/speechtotext/v1/jobs/job-url/transcript") =>
                Json(TranscriptJson),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var client = CreateClient(handler);

        var result = await client.TranscribeAsync(
            Stream.Null,
            new RevAITranscriptionOptions
            {
                Language = "en",
                MediaUrl = "https://example.com/audio.mp3",
            });

        result.Text.Should().Be("Hello world. Again.");
        result.ResponseId.Should().Be("job-url");
        result.EndTime.Should().Be(TimeSpan.FromSeconds(3));

        handler.Requests.Should().HaveCount(2);
        var submit = handler.Requests[0];
        submit.ContentType.Should().StartWith("application/json");
        submit.Body.Should().Contain("\"media_url\":\"https://example.com/audio.mp3\"");
        submit.Body.Should().Contain("\"language\":\"en\"");
    }

    [TestMethod]
    public async Task TranscribeAsyncFailedJobThrowsWithFailureDetail()
    {
        var handler = new FakeHandler((_, _) =>
            Json("""{"id":"job-failed","status":"failed","failure":"invalid_media","failure_detail":"bad codec"}"""));
        using var client = CreateClient(handler);
        using var audio = new MemoryStream([1, 2, 3]);

        var act = async () => await client.TranscribeAsync(audio);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Rev.ai transcription job job-failed failed: bad codec");
        // No language option -> no options part in the multipart body.
        handler.Requests.Should().HaveCount(1);
        handler.Requests[0].Body.Should().NotContain("name=options");
    }

    [TestMethod]
    public async Task MeaiGetTextAsyncDelegatesToNativeSurface()
    {
        var handler = new FakeHandler((request, _) => (request.Method.Method, request.RequestUri!.AbsolutePath) switch
        {
            ("POST", "/speechtotext/v1/jobs") =>
                Json("""{"id":"job-meai","status":"transcribed","duration_seconds":7}"""),
            ("GET", "/speechtotext/v1/jobs/job-meai/transcript") =>
                Json(TranscriptJson),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var client = CreateClient(handler);
        Microsoft.Extensions.AI.ISpeechToTextClient sttClient = client;
        using var audio = new MemoryStream(Encoding.UTF8.GetBytes("fake-audio-bytes"));

        var response = await sttClient.GetTextAsync(
            audio,
            new Microsoft.Extensions.AI.SpeechToTextOptions { SpeechLanguage = "en" });

        response.Text.Should().Be("Hello world. Again.");
        response.ResponseId.Should().Be("job-meai");
        response.StartTime.Should().Be(TimeSpan.Zero);
        response.EndTime.Should().Be(TimeSpan.FromSeconds(7));
        response.RawRepresentation.Should().BeOfType<Transcript>();
        handler.Requests[0].Body.Should().Contain("""{"language":"en"}""");
    }
}
