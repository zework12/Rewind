namespace Rewind.Audio;

/// <summary>Track titles written into clips and shown in the interface — one place, one wording.</summary>
public static class TrackNames
{
    public const string Mix = "Общий звук";
    public const string Microphone = "Микрофон";
    public const string VoiceChat = "Голосовой чат";
    public const string System = "Системный звук";

    public static string VoiceChatOf(string? app) =>
        string.IsNullOrWhiteSpace(app) ? VoiceChat : $"{VoiceChat} ({app})";
}
