#nullable enable

using System.Text;

namespace RevAI;

/// <summary>
/// Options for the native <see cref="RevAIClient.TranscribeAsync"/> surface.
/// No Microsoft.Extensions.AI types are involved.
/// </summary>
public sealed class RevAITranscriptionOptions
{
    /// <summary>
    /// Language code of the audio (for example <c>"en"</c>), or <see langword="null"/>
    /// to let Rev.ai detect it.
    /// </summary>
    public string? Language { get; set; }

    /// <summary>
    /// URL of the media to transcribe. When set (non-empty), the job is submitted
    /// by URL and the audio stream passed to <see cref="RevAIClient.TranscribeAsync"/>
    /// is not uploaded.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design", "CA1056:URI-like properties should not be strings",
        Justification = "Mirrors the generated SubmitTranscriptionJobRequest.MediaUrl string surface.")]
    public string? MediaUrl { get; set; }
}

/// <summary>
/// Result of <see cref="RevAIClient.TranscribeAsync"/>: the flattened transcript
/// text plus the typed native job and transcript payloads.
/// </summary>
public sealed class RevAITranscriptionResult
{
    /// <summary>
    /// Full transcript text built from the transcript monologues, trimmed.
    /// </summary>
    public required string Text { get; init; }

    /// <summary>
    /// The Rev.ai transcription job id.
    /// </summary>
    public string? ResponseId { get; init; }

    /// <summary>
    /// Start offset of the transcription within the audio (always zero).
    /// </summary>
    public TimeSpan? StartTime { get; init; }

    /// <summary>
    /// End offset derived from the job duration, when Rev.ai reported one.
    /// </summary>
    public TimeSpan? EndTime { get; init; }

    /// <summary>
    /// The completed native transcription job.
    /// </summary>
    public required TranscriptionJob Job { get; init; }

    /// <summary>
    /// The raw native transcript (monologues and elements) as returned by Rev.ai.
    /// </summary>
    public required Transcript Transcript { get; init; }
}

public sealed partial class RevAIClient
{
    /// <summary>
    /// Transcribes audio end to end on the native Rev.ai surface: submits a
    /// transcription job (multipart upload of <paramref name="audioStream"/>, or by
    /// <see cref="RevAITranscriptionOptions.MediaUrl"/> when set), polls every
    /// 2 seconds until the job completes, then fetches the transcript.
    /// </summary>
    /// <param name="audioStream">Audio to upload; ignored when a media URL is set.</param>
    /// <param name="options">Native transcription options, or <see langword="null"/> for defaults.</param>
    /// <param name="cancellationToken">The token to cancel the operation with.</param>
    /// <exception cref="InvalidOperationException">The transcription job failed.</exception>
    public async Task<RevAITranscriptionResult> TranscribeAsync(
        Stream audioStream,
        RevAITranscriptionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        _ = audioStream ?? throw new ArgumentNullException(nameof(audioStream));

        TranscriptionJob job;
        if (options?.MediaUrl is { Length: > 0 } mediaUrl)
        {
            job = await TranscriptionJobs.SubmitTranscriptionJobAsync(
                mediaUrl: mediaUrl,
                language: options.Language is { Length: > 0 } lang
                    ? SubmitTranscriptionJobRequestLanguageExtensions.ToEnum(lang)
                    : null,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // Upload audio via multipart/form-data manually
            job = await SubmitMultipartTranscriptionJobAsync(
                audioStream: audioStream,
                language: options?.Language,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        // Poll until job completes
        while (job.Status == TranscriptionJobStatus.InProgress)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            job = await TranscriptionJobs.GetTranscriptionJobByIdAsync(
                id: job.Id!,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        if (job.Status == TranscriptionJobStatus.Failed)
        {
            throw new InvalidOperationException(
                $"Rev.ai transcription job {job.Id} failed: {job.FailureDetail ?? job.Failure?.ToValueString() ?? "unknown error"}");
        }

        // Get transcript
        var transcript = await Transcript.GetTranscriptAsync(
            id: job.Id!,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        // Build full text from monologues
        var textBuilder = new StringBuilder();
        if (transcript.Monologues is { Count: > 0 })
        {
            foreach (var monologue in transcript.Monologues)
            {
                if (monologue.Elements is not { Count: > 0 }) continue;
                foreach (var element in monologue.Elements)
                {
                    if (element.Value is { Length: > 0 })
                    {
                        textBuilder.Append(element.Value);
                    }
                }
            }
        }

        TimeSpan? endTime = job.DurationSeconds > 0
            ? TimeSpan.FromSeconds(job.DurationSeconds.Value)
            : null;

        return new RevAITranscriptionResult
        {
            Text = textBuilder.ToString().Trim(),
            ResponseId = job.Id,
            StartTime = TimeSpan.Zero,
            EndTime = endTime,
            Job = job,
            Transcript = transcript,
        };
    }

    private async Task<TranscriptionJob> SubmitMultipartTranscriptionJobAsync(
        Stream audioStream,
        string? language,
        CancellationToken cancellationToken)
    {
        using var content = new MultipartFormDataContent();
        using var streamContent = new StreamContent(audioStream);
        streamContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/mpeg");
        content.Add(streamContent, "media", "audio.mp3");

        if (language is { Length: > 0 })
        {
#pragma warning disable CA2000 // MultipartFormDataContent disposes its children
            content.Add(new StringContent($"{{\"language\":\"{language}\"}}",
                Encoding.UTF8, "application/json"), "options");
#pragma warning restore CA2000
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "/speechtotext/v1/jobs")
        {
            Content = content,
        };

        foreach (var authorization in TranscriptionJobs.Authorizations)
        {
            if (authorization.Type is "Http" or "OAuth2")
            {
                request.Headers.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue(
                        authorization.Name, authorization.Value);
            }
        }

        var httpClient = TranscriptionJobs.HttpClient;
        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var responseContent = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return TranscriptionJob.FromJson(responseContent, TranscriptionJobs.JsonSerializerContext)
               ?? throw new InvalidOperationException("Failed to deserialize transcription job response.");
    }
}
