using System;

namespace NotMEM.Core.Services;

public enum VoiceAppendFormat
{
    Checklist,
    Timestamped,
    Plain
}

public static class VoiceTextFormatter
{
    public static string FormatForWorkPlan(
        string rawTranscript,
        VoiceAppendFormat format,
        DateTimeOffset? timestamp = null)
    {
        var cleaned = (rawTranscript ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(cleaned))
            return string.Empty;

        var localTime = (timestamp ?? DateTimeOffset.Now).ToLocalTime();
        return format switch
        {
            VoiceAppendFormat.Checklist => $"- [ ] {cleaned}",
            VoiceAppendFormat.Timestamped => $"- [{localTime:HH:mm}] {cleaned}",
            _ => cleaned
        };
    }

    public static string BuildAppendPayload(string existingText, string formattedLine)
    {
        if (string.IsNullOrEmpty(formattedLine))
            return string.Empty;

        if (string.IsNullOrEmpty(existingText))
            return formattedLine;

        if (existingText.EndsWith('\n') || existingText.EndsWith('\r'))
            return formattedLine;

        return "\r\n" + formattedLine;
    }
}
