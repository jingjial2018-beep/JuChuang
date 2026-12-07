using JuChuang.Models;

namespace JuChuang.Services;

/// <summary>
/// Activity is only a request to scan. A notification requires a known
/// baseline and a newly observed unread badge.
/// </summary>
internal static class BadgeAttentionPolicy
{
    internal static bool RequiresConfirmation(ClientKind kind, BadgeResult? previousStable,
        int? countedBaseline, BadgeResult current, bool isViewed)
    {
        if (current.Confidence == BadgeConfidenceLevel.NoBadge)
            return previousStable is { HasAlert: true };

        // Seeing an increase in the foreground consumes it silently. Holding
        // it for the next scan could announce it after the user switches away.
        return kind == ClientKind.WeChat
            && current.Confidence == BadgeConfidenceLevel.High
            && countedBaseline is { } previous
            && (current.Number < previous || (!isViewed && current.Number > previous));
    }

    // A dot can appear while the same count is being re-rendered.
    internal static bool ObserveCountedUnread(ref int? previousCount, BadgeResult confirmed)
    {
        if (confirmed.Confidence != BadgeConfidenceLevel.High)
        {
            return false;
        }

        bool increased = previousCount.HasValue && confirmed.Number > previousCount.Value;
        previousCount = confirmed.Number;
        return increased;
    }

    internal static bool IsNewUnread(BadgeResult? previousStable, BadgeResult current)
    {
        if (previousStable is null || current.Confidence == BadgeConfidenceLevel.NoBadge)
        {
            return false;
        }

        var previous = previousStable.Value;
        if (previous.Confidence == BadgeConfidenceLevel.NoBadge)
        {
            return true;
        }

        // A dot becoming a count can be improved recognition, not a new message.
        return previous.Confidence == BadgeConfidenceLevel.High
            && current.Confidence == BadgeConfidenceLevel.High
            && current.Number > previous.Number;
    }
}

