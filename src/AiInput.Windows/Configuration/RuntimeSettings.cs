namespace AiInput.Windows.Configuration;

using AiInput.Windows.Polish;

public sealed class RuntimeSettings
{
    private readonly AppOptions _options;
    private readonly object _gate = new();

    public RuntimeSettings(AppOptions options)
    {
        _options = options;
        SelectedSpeechProfile = options.Runtime.SelectedSpeechProfile;
        SelectedPolishProfile = options.Runtime.SelectedPolishProfile;
        SelectedGistProfile = string.IsNullOrWhiteSpace(options.Runtime.SelectedGistProfile)
            ? options.Runtime.SelectedPolishProfile
            : options.Runtime.SelectedGistProfile;
    }

    public string SelectedSpeechProfile { get; private set; }
    public string SelectedPolishProfile { get; private set; }
    public string SelectedGistProfile { get; private set; }

    // Commit the same validated snapshot the settings editor just persisted.
    public void Apply(AppOptions draft)
    {
        lock (_gate)
        {
            _options.SpeechProfiles = draft.SpeechProfiles;
            _options.PolishProfiles = draft.PolishProfiles;
            _options.Runtime = draft.Runtime;
            _options.SemanticActions = draft.SemanticActions;
            _options.AutoPolish = draft.AutoPolish;
            _options.AsrHotwords = draft.AsrHotwords;
            _options.SpeechOutput = draft.SpeechOutput;
            // The capture, cache, injector and punctuation service retain these objects.
            _options.Audio.MicrophoneDeviceNumber = draft.Audio.MicrophoneDeviceNumber;
            _options.Audio.ToggleMaxSeconds = draft.Audio.ToggleMaxSeconds;
            _options.Audio.RetainedRecordingCount = draft.Audio.RetainedRecordingCount;
            _options.Injection.AutoPaste = draft.Injection.AutoPaste;
            _options.Injection.KeepTranscriptInClipboard = draft.Injection.KeepTranscriptInClipboard;
            _options.Injection.RestoreClipboardText = draft.Injection.RestoreClipboardText;
            _options.Injection.PasteDelayMilliseconds = draft.Injection.PasteDelayMilliseconds;
            _options.Injection.WordReplacements = draft.Injection.WordReplacements;
            _options.Injection.ContextRules = draft.Injection.ContextRules;
            _options.ContextCache.Enabled = draft.ContextCache.Enabled;
            _options.ContextCache.FilePath = draft.ContextCache.FilePath;
            _options.ContextCache.MaxEntries = draft.ContextCache.MaxEntries;
            _options.ContextCache.MaxEntryCharacters = draft.ContextCache.MaxEntryCharacters;
            _options.ContextCache.MaxPromptCharacters = draft.ContextCache.MaxPromptCharacters;
            _options.ContextCache.PromptEntries = draft.ContextCache.PromptEntries;
            _options.ContextCache.SaveRawTranscript = draft.ContextCache.SaveRawTranscript;
            _options.PunctuationRestore.Enabled = draft.PunctuationRestore.Enabled;
            _options.PunctuationRestore.BaseUrl = draft.PunctuationRestore.BaseUrl;
            _options.PunctuationRestore.TimeoutSeconds = draft.PunctuationRestore.TimeoutSeconds;
            SelectedSpeechProfile = draft.Runtime.SelectedSpeechProfile;
            SelectedPolishProfile = draft.Runtime.SelectedPolishProfile;
            SelectedGistProfile = draft.Runtime.SelectedGistProfile;
        }
    }

    public SpeechOptions GetSpeechOptions()
    {
        lock (_gate)
        {
            var copy = SettingsFile.Copy(_options.SpeechProfiles[SelectedSpeechProfile]);
            if (!_options.SpeechOutput.AutoSegmentLongAudio)
                copy.LocalAsrServer.ProgressiveStreamingEnabled = false;
            return copy;
        }
    }

    public PolishOptions GetPolishOptions(PolishTaskKind taskKind = PolishTaskKind.Polish)
    {
        lock (_gate)
        {
            var name = taskKind == PolishTaskKind.Polish ? SelectedPolishProfile : SelectedGistProfile;
            return SettingsFile.Copy(_options.PolishProfiles[name]);
        }
    }
}
