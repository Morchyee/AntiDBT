using System.Text;

namespace AntiDbt.Core;

public static class SubtitleExporter
{
    public static string ToSrt(IReadOnlyList<CaptionSegment> rows, bool includeProvisional = false)
        => Timed(rows, includeProvisional, vtt: false);

    public static string ToVtt(IReadOnlyList<CaptionSegment> rows, bool includeProvisional = false)
        => Timed(rows, includeProvisional, vtt: true);

    // TranscriptStart anchors the first revision on the capture clock. For retained
    // sessions concatenate their clocks, preserving each session's initial gap.
    private static string Timed(IReadOnlyList<CaptionSegment> rows, bool includeProvisional, bool vtt)
    {
        var sb = new StringBuilder();
        if (vtt) sb.AppendLine("WEBVTT").AppendLine();
        long offset = 0;
        int index = 0;
        var sessions = rows.Where(r => !string.IsNullOrWhiteSpace(r.SourceText))
            .GroupBy(r => r.SessionId).OrderBy(g => g.Key);
        foreach (var session in sessions)
        {
            var cues = session.OrderBy(r => r.TranscriptStart).ToArray();
            var starts = cues.Select(r => Math.Max(0, r.TranscriptStart.Ticks / TimeSpan.TicksPerMillisecond)).ToArray();
            // Distribute simultaneous cues over their shared interval. A one-ms
            // minimum only matters when there are more cues than milliseconds.
            for (int i = 0; i < starts.Length;)
            {
                int next = i + 1;
                long latestEnd = cues[i].AudioEnd.Ticks / TimeSpan.TicksPerMillisecond;
                while (next < starts.Length && starts[next] == starts[i])
                {
                    latestEnd = Math.Max(latestEnd, cues[next].AudioEnd.Ticks / TimeSpan.TicksPerMillisecond);
                    next++;
                }
                if (latestEnd <= starts[i]) latestEnd = starts[i] + 1500L * (next - i);
                if (next < starts.Length) latestEnd = Math.Min(latestEnd, starts[next]);
                long step = Math.Max(1, (latestEnd - starts[i]) / (next - i));
                for (int j = i + 1; j < next; j++) starts[j] = starts[j - 1] + step;
                i = next;
            }
            long sessionEnd = 0;
            for (int i = 0; i < cues.Length; i++)
            {
                var row = cues[i];
                long start = Math.Max(sessionEnd, starts[i]);
                long end = row.AudioEnd.Ticks / TimeSpan.TicksPerMillisecond;
                if (end <= start) end = start + Math.Max(1500L, row.SourceText.Length * 80L);
                // Trim an overlapping cue rather than shifting every subsequent cue.
                if (i + 1 < cues.Length)
                    end = Math.Min(end, Math.Max(start + 1, starts[i + 1]));
                sb.AppendLine((++index).ToString(System.Globalization.CultureInfo.InvariantCulture));
                sb.AppendLine($"{Stamp(offset + start, vtt)} --> {Stamp(offset + end, vtt)}");
                sb.AppendLine(row.SourceText.Trim());
                var text = string.IsNullOrWhiteSpace(row.TranslationText) && includeProvisional
                    ? row.ProvisionalTranslationText : row.TranslationText;
                if (!string.IsNullOrWhiteSpace(text)) sb.AppendLine(text.Trim());
                sb.AppendLine();
                sessionEnd = end;
            }
            offset += sessionEnd;
        }
        return sb.ToString().TrimEnd();
    }

    private static string Stamp(long ms, bool vtt) => FormattableString.Invariant(
        $"{ms / 3600000:D2}:{ms / 60000 % 60:D2}:{ms / 1000 % 60:D2}{(vtt ? '.' : ',')}{ms % 1000:D3}");

    public static string ToText(IReadOnlyList<CaptionSegment> rows, bool includeProvisional = false)
    {
        var sb = new StringBuilder();

        foreach (var row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.SourceText))
                continue;

            var trans = row.TranslationText;
            if (string.IsNullOrWhiteSpace(trans) && includeProvisional)
                trans = row.ProvisionalTranslationText;

            sb.AppendLine(row.SourceText.Trim());
            if (!string.IsNullOrWhiteSpace(trans))
                sb.AppendLine(trans.Trim());
            sb.AppendLine();
        }

        return sb.ToString().TrimEnd();
    }
}
