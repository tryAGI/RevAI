#nullable enable

using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace RevAI;

public partial class RevAIClient : ISpeechToTextClient
{
    private SpeechToTextClientMetadata? _speechMetadata;

    /// <inheritdoc />
    object? ISpeechToTextClient.GetService(Type serviceType, object? serviceKey) =>
        serviceType is null ? throw new ArgumentNullException(nameof(serviceType)) :
        serviceKey is not null ? null :
        serviceType == typeof(SpeechToTextClientMetadata) ? (_speechMetadata ??= new("rev.ai", new Uri(DefaultBaseUrl))) :
        serviceType.IsInstanceOfType(this) ? this :
        null;

    /// <inheritdoc />
    async Task<SpeechToTextResponse> ISpeechToTextClient.GetTextAsync(
        Stream audioSpeechStream,
        SpeechToTextOptions? options,
        CancellationToken cancellationToken)
    {
        _ = audioSpeechStream ?? throw new ArgumentNullException(nameof(audioSpeechStream));

        // Submit transcription job via URL if provided via RawRepresentationFactory,
        // otherwise use multipart file upload. The work itself lives on the native
        // TranscribeAsync surface; this is only the MEAI adapter over it.
        string? mediaUrl = (options?.RawRepresentationFactory?.Invoke(this) as SubmitTranscriptionJobRequest)?.MediaUrl;

        var result = await TranscribeAsync(
            audioSpeechStream,
            new RevAITranscriptionOptions
            {
                Language = options?.SpeechLanguage,
                MediaUrl = mediaUrl,
            },
            cancellationToken).ConfigureAwait(false);

        return new SpeechToTextResponse(result.Text)
        {
            RawRepresentation = result.Transcript,
            ResponseId = result.ResponseId,
            StartTime = result.StartTime,
            EndTime = result.EndTime,
        };
    }

    /// <inheritdoc />
    async IAsyncEnumerable<SpeechToTextResponseUpdate> ISpeechToTextClient.GetStreamingTextAsync(
        Stream audioSpeechStream,
        SpeechToTextOptions? options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Rev.ai doesn't have a streaming REST API — use the non-streaming path
        var response = await ((ISpeechToTextClient)this).GetTextAsync(
            audioSpeechStream, options, cancellationToken).ConfigureAwait(false);

        yield return new SpeechToTextResponseUpdate
        {
            Kind = SpeechToTextResponseUpdateKind.SessionOpen,
            ResponseId = response.ResponseId,
        };

        yield return new SpeechToTextResponseUpdate(response.Text)
        {
            Kind = SpeechToTextResponseUpdateKind.TextUpdated,
            ResponseId = response.ResponseId,
            StartTime = response.StartTime,
            EndTime = response.EndTime,
            RawRepresentation = response.RawRepresentation,
        };

        yield return new SpeechToTextResponseUpdate
        {
            Kind = SpeechToTextResponseUpdateKind.SessionClose,
            ResponseId = response.ResponseId,
        };
    }
}
