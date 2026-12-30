using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace EpsonAM5000Monitor;

internal static class IppJobReader
{
    public sealed record IppCompletedJob(
        string UniqueId,
        int JobId,
        string User,
        string JobName,
        DateTime CompletedAt,
        int Pages,
        string Result);

    public static async Task<List<IppCompletedJob>> ReadCompletedJobsAsync(
        HttpClient http,
        string printerAddress,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(printerAddress, UriKind.Absolute, out var baseUri) || string.IsNullOrWhiteSpace(baseUri.Host))
            return [];

        var host = baseUri.Host;
        var candidates = new[]
        {
            $"https://{host}:631/ipp/print",
            $"http://{host}:631/ipp/print"
        };

        foreach (var endpoint in candidates)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));

                var ippUri = endpoint.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    ? "ipps://" + endpoint["https://".Length..]
                    : "ipp://" + endpoint["http://".Length..];

                var payload = BuildGetJobsRequest(ippUri, "completed");
                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Version = HttpVersion.Version11,
                    VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
                    Content = new ByteArrayContent(payload)
                };
                request.Headers.ConnectionClose = true;
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/ipp");

                using var response = await http.SendAsync(request, timeout.Token);
                if (!response.IsSuccessStatusCode) continue;

                var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
                if (TryParseGetJobsResponse(bytes, out var jobs))
                    return jobs;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Try next IPP endpoint candidate.
            }
        }

        return [];
    }

    private static byte[] BuildGetJobsRequest(string printerUri, string whichJobs)
    {
        using var ms = new MemoryStream(256);
        // IPP 2.0, Operation Get-Jobs (0x000A), Request ID 1
        ms.WriteByte(0x02);
        ms.WriteByte(0x00);
        ms.WriteByte(0x00);
        ms.WriteByte(0x0A);
        ms.WriteByte(0x00);
        ms.WriteByte(0x00);
        ms.WriteByte(0x00);
        ms.WriteByte(0x01);

        // Operation attributes group
        ms.WriteByte(0x01);
        WriteStringAttribute(ms, 0x47, "attributes-charset", "utf-8");
        WriteStringAttribute(ms, 0x48, "attributes-natural-language", "en");
        WriteStringAttribute(ms, 0x45, "printer-uri", printerUri);
        WriteStringAttribute(ms, 0x44, "which-jobs", whichJobs);
        WriteStringAttribute(ms, 0x44, "requested-attributes", "all");

        // End of attributes
        ms.WriteByte(0x03);
        return ms.ToArray();
    }

    private static void WriteStringAttribute(Stream stream, byte tag, string name, string value)
    {
        var nameBytes = Encoding.ASCII.GetBytes(name);
        var valueBytes = Encoding.UTF8.GetBytes(value);
        stream.WriteByte(tag);
        WriteUInt16BigEndian(stream, (ushort)nameBytes.Length);
        stream.Write(nameBytes, 0, nameBytes.Length);
        WriteUInt16BigEndian(stream, (ushort)valueBytes.Length);
        stream.Write(valueBytes, 0, valueBytes.Length);
    }

    private static void WriteUInt16BigEndian(Stream stream, ushort value)
    {
        stream.WriteByte((byte)(value >> 8));
        stream.WriteByte((byte)(value & 0xFF));
    }

    internal static bool TryParseGetJobsResponse(byte[] bytes, out List<IppCompletedJob> jobs)
    {
        var parsedJobs = new List<IppCompletedJob>();
        jobs = parsedJobs;
        if (bytes.Length < 8) return false;

        var statusCode = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(2, 2));
        if (statusCode > 0x00FF) return false;

        var offset = 8;
        Dictionary<string, object>? currentJob = null;
        var inJobGroup = false;
        var collectionDepth = 0;
        var lastAttrName = "";

        void FlushJob()
        {
            if (currentJob is null) return;
            var parsed = BuildJob(currentJob);
            if (parsed is not null) parsedJobs.Add(parsed);
            currentJob = null;
        }

        while (offset < bytes.Length)
        {
            var tag = bytes[offset++];
            if (tag == 0x03) break; // end-of-attributes-tag

            if (tag <= 0x0F)
            {
                FlushJob();
                inJobGroup = tag == 0x02;
                collectionDepth = 0;
                lastAttrName = "";
                if (inJobGroup) currentJob = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                continue;
            }

            if (offset + 2 > bytes.Length) break;
            var nameLen = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset, 2));
            offset += 2;
            if (offset + nameLen + 2 > bytes.Length) break;

            var attrName = nameLen > 0 ? Encoding.ASCII.GetString(bytes, offset, nameLen) : lastAttrName;
            if (nameLen > 0 && collectionDepth == 0) lastAttrName = attrName;
            offset += nameLen;

            var valueLen = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset, 2));
            offset += 2;
            if (offset + valueLen > bytes.Length) break;

            var valueSpan = bytes.AsSpan(offset, valueLen);
            offset += valueLen;

            if (tag == 0x34) // begCollection
            {
                collectionDepth++;
                continue;
            }
            if (tag == 0x37) // endCollection
            {
                if (collectionDepth > 0) collectionDepth--;
                continue;
            }

            if (!inJobGroup || currentJob is null || collectionDepth > 0 || string.IsNullOrEmpty(attrName))
                continue;

            object? decoded = tag switch
            {
                0x21 or 0x23 when valueLen == 4 => BinaryPrimitives.ReadInt32BigEndian(valueSpan),
                0x22 when valueLen == 1 => valueSpan[0] != 0,
                0x31 when valueLen == 11 => DecodeIppDateTime(valueSpan),
                0x35 or 0x36 => DecodeStringWithLanguage(valueSpan),
                0x41 or 0x42 or 0x44 or 0x45 or 0x47 or 0x48 or 0x49 => Encoding.UTF8.GetString(valueSpan),
                _ => null
            };

            if (decoded is not null && !currentJob.ContainsKey(attrName))
                currentJob[attrName] = decoded;
        }

        FlushJob();
        return true;
    }

    private static IppCompletedJob? BuildJob(Dictionary<string, object> attrs)
    {
        var jobState = attrs.TryGetValue("job-state", out var stateObj) && stateObj is int s ? s : 0;
        // 7 = canceled, 8 = aborted, 9 = completed
        if (jobState is not (7 or 8 or 9)) return null;

        var pages = attrs.TryGetValue("job-impressions-completed", out var impObj) && impObj is int imp ? imp : 0;
        if (pages <= 0 && attrs.TryGetValue("job-media-sheets-completed", out var sheetsObj) && sheetsObj is int sheets)
            pages = sheets;
        if (pages <= 0) return null;

        var jobId = attrs.TryGetValue("job-id", out var idObj) && idObj is int id ? id : 0;
        var rawUser = attrs.TryGetValue("job-originating-user-name", out var userObj) && userObj is string u ? u.Trim() : "";
        var user = rawUser.Contains('\\') ? rawUser[(rawUser.LastIndexOf('\\') + 1)..].Trim() : rawUser;
        if (string.IsNullOrWhiteSpace(user)) user = AppText.CanonicalUnknownUser;

        var jobName = attrs.TryGetValue("job-name", out var nameObj) && nameObj is string n ? n.Trim() : "";
        var completedAt =
            attrs.TryGetValue("date-time-at-completed", out var dtComp) && dtComp is DateTime c ? c
            : attrs.TryGetValue("date-time-at-processing", out var dtProc) && dtProc is DateTime p ? p
            : attrs.TryGetValue("date-time-at-creation", out var dtCrea) && dtCrea is DateTime cr ? cr
            : DateTime.Now;

        if (completedAt.Date > DateTime.Now.Date) return null;

        var uuid = attrs.TryGetValue("job-uuid", out var uuidObj) && uuidObj is string uu ? uu.Trim() : "";
        var uniqueId = !string.IsNullOrWhiteSpace(uuid)
            ? $"IPP-{uuid}"
            : $"IPP-{jobId}-{completedAt:yyyyMMddHHmmss}";

        var result = jobState switch
        {
            9 => "OK",
            7 => "Cancel",
            _ => "Error"
        };

        return new IppCompletedJob(uniqueId, jobId, user, jobName, completedAt, pages, result);
    }

    private static string DecodeStringWithLanguage(ReadOnlySpan<byte> span)
    {
        if (span.Length < 4) return "";
        var langLen = BinaryPrimitives.ReadUInt16BigEndian(span[..2]);
        if (2 + langLen + 2 > span.Length) return "";
        var textLen = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(2 + langLen, 2));
        var textStart = 4 + langLen;
        if (textStart + textLen > span.Length) return "";
        return Encoding.UTF8.GetString(span.Slice(textStart, textLen));
    }

    private static DateTime? DecodeIppDateTime(ReadOnlySpan<byte> span)
    {
        try
        {
            var year = BinaryPrimitives.ReadUInt16BigEndian(span[..2]);
            var month = span[2];
            var day = span[3];
            var hour = span[4];
            var minute = span[5];
            var second = span[6];
            var tzSign = (char)span[8];
            var tzHours = span[9];
            var tzMinutes = span[10];

            if (year < 2000 || month is < 1 or > 12 || day is < 1 or > 31) return null;
            var wallClock = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Local);
            if (tzSign is '+' or '-' && tzHours <= 14 && tzMinutes < 60)
            {
                // Epson printers encode local wall-clock time with +00:00; keep it deterministic.
                if (tzHours == 0 && tzMinutes == 0)
                    return wallClock;
                var offset = new TimeSpan(tzSign == '-' ? -tzHours : tzHours, tzSign == '-' ? -tzMinutes : tzMinutes, 0);
                return new DateTimeOffset(year, month, day, hour, minute, second, offset).LocalDateTime;
            }
            return wallClock;
        }
        catch
        {
            return null;
        }
    }
}
