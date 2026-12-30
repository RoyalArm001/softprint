using System.Net;
using System.Net.Sockets;
using System.Text;

namespace EpsonAM5000Monitor;

internal static class SnmpLiteClient
{
    private const int SnmpPort = 161;
    private static int _nextRequestId = 1000;

    public sealed record SupplyReading(
        string Name,
        string Type,
        string ColorName,
        int Level,
        int MaxCapacity,
        int? Percent);

    public static async Task<string?> ReadSysDescrAsync(string host, string community, CancellationToken cancellationToken, int timeoutMs = 1200)
    {
        if (string.IsNullOrWhiteSpace(host)) return null;
        var cleanCommunity = string.IsNullOrWhiteSpace(community) ? "public" : community.Trim();
        var value = await GetSingleAsync(host, cleanCommunity, [1, 3, 6, 1, 2, 1, 1, 1, 0], cancellationToken, timeoutMs);
        return value is SnmpValue.StringValue s && !string.IsNullOrWhiteSpace(s.Value) ? s.Value.Trim() : null;
    }

    public static async Task<int?> ReadTotalPageCountAsync(string host, string community, CancellationToken cancellationToken, int timeoutMs = 2200)
    {
        if (string.IsNullOrWhiteSpace(host)) return null;
        var cleanCommunity = string.IsNullOrWhiteSpace(community) ? "public" : community.Trim();
        var value = await GetSingleAsync(host, cleanCommunity, [1, 3, 6, 1, 2, 1, 43, 10, 2, 1, 4, 1, 1], cancellationToken, timeoutMs);
        return value is SnmpValue.IntegerValue i && i.Value >= 0 ? (int)Math.Min(int.MaxValue, i.Value) : null;
    }

    public static async Task<List<SupplyReading>> ReadSuppliesAsync(string host, string community, CancellationToken cancellationToken)
    {
        var result = new List<SupplyReading>();
        if (string.IsNullOrWhiteSpace(host)) return result;
        var cleanCommunity = string.IsNullOrWhiteSpace(community) ? "public" : community.Trim();

        for (var index = 1; index <= 16; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var descVal = await GetSingleAsync(host, cleanCommunity, [1, 3, 6, 1, 2, 1, 43, 11, 1, 1, 6, 1, index], cancellationToken);
            if (descVal is not SnmpValue.StringValue descStr || string.IsNullOrWhiteSpace(descStr.Value))
            {
                if (index == 1) break;
                // Some printers leave small gaps, allow up to index 4 before stopping.
                if (index >= 4 && result.Count > 0) continue;
                break;
            }

            var typeVal = await GetSingleAsync(host, cleanCommunity, [1, 3, 6, 1, 2, 1, 43, 11, 1, 1, 5, 1, index], cancellationToken);
            var maxVal = await GetSingleAsync(host, cleanCommunity, [1, 3, 6, 1, 2, 1, 43, 11, 1, 1, 8, 1, index], cancellationToken);
            var lvlVal = await GetSingleAsync(host, cleanCommunity, [1, 3, 6, 1, 2, 1, 43, 11, 1, 1, 9, 1, index], cancellationToken);
            var colorVal = await GetSingleAsync(host, cleanCommunity, [1, 3, 6, 1, 2, 1, 43, 12, 1, 1, 4, 1, index], cancellationToken);

            var level = lvlVal is SnmpValue.IntegerValue lv ? (int)lv.Value : -2;
            var max = maxVal is SnmpValue.IntegerValue mv ? (int)mv.Value : -2;
            var typeCode = typeVal is SnmpValue.IntegerValue tv ? (int)tv.Value : 1;
            var typeName = typeCode switch
            {
                3 or 21 => "toner",
                4 => "waste-toner",
                5 => "toner-cartridge",
                6 or 15 or 16 => "ink",
                10 => "opc",
                17 => "fuser",
                _ => "other"
            };

            int? percent = null;
            if (level >= 0 && max > 0)
                percent = Math.Clamp((int)Math.Round(level * 100.0 / max), 0, 100);
            else if (level == 0)
                percent = 0;

            var colorName = colorVal is SnmpValue.StringValue cs ? cs.Value.Trim() : "";
            result.Add(new SupplyReading(descStr.Value.Trim(), typeName, colorName, level, max, percent));
        }

        return result;
    }

    private static async Task<SnmpValue?> GetSingleAsync(string host, string community, int[] oid, CancellationToken cancellationToken, int timeoutMs = 2200)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));

            IPAddress? targetIp = null;
            if (!IPAddress.TryParse(host, out targetIp))
            {
                var addresses = await Dns.GetHostAddressesAsync(host, timeout.Token);
                targetIp = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses.FirstOrDefault();
            }
            if (targetIp is null) return null;

            var requestId = Interlocked.Increment(ref _nextRequestId);
            var packet = BuildSnmpGetPacket(community, requestId, oid);

            using var udp = new UdpClient(targetIp.AddressFamily);
            await udp.SendAsync(packet, new IPEndPoint(targetIp, SnmpPort), timeout.Token);
            var received = await udp.ReceiveAsync(timeout.Token);
            return ParseSnmpGetResponse(received.Buffer, requestId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static byte[] BuildSnmpGetPacket(string community, int requestId, int[] oid)
    {
        var encodedOid = EncodeOid(oid);
        var varBind = WrapTlv(0x30, Concat(WrapTlv(0x06, encodedOid), [0x05, 0x00]));
        var varBindList = WrapTlv(0x30, varBind);

        var pduBody = Concat(
            WrapTlv(0x02, EncodeInt(requestId)),
            WrapTlv(0x02, [0x00]), // error-status
            WrapTlv(0x02, [0x00]), // error-index
            varBindList);
        var pdu = WrapTlv(0xA0, pduBody); // GetRequest-PDU

        var messageBody = Concat(
            WrapTlv(0x02, [0x01]), // SNMPv2c (version 1)
            WrapTlv(0x04, Encoding.UTF8.GetBytes(community)),
            pdu);
        return WrapTlv(0x30, messageBody);
    }

    private static SnmpValue? ParseSnmpGetResponse(byte[] buffer, int expectedRequestId)
    {
        var offset = 0;
        if (!TryReadTlv(buffer, ref offset, out var msgTag, out var msgSpan) || msgTag != 0x30) return null;

        var mOff = 0;
        if (!TryReadTlv(msgSpan, ref mOff, out var verTag, out _) || verTag != 0x02) return null;
        if (!TryReadTlv(msgSpan, ref mOff, out var commTag, out _) || commTag != 0x04) return null;
        if (!TryReadTlv(msgSpan, ref mOff, out var pduTag, out var pduSpan) || pduTag != 0xA2) return null;

        var pOff = 0;
        if (!TryReadTlv(pduSpan, ref pOff, out var reqTag, out var reqSpan) || reqTag != 0x02) return null;
        if (DecodeSignedInt(reqSpan) != expectedRequestId) return null;
        if (!TryReadTlv(pduSpan, ref pOff, out var errTag, out var errSpan) || errTag != 0x02) return null;
        if (DecodeSignedInt(errSpan) != 0) return null;
        if (!TryReadTlv(pduSpan, ref pOff, out var errIdxTag, out _) || errIdxTag != 0x02) return null;
        if (!TryReadTlv(pduSpan, ref pOff, out var listTag, out var listSpan) || listTag != 0x30) return null;

        var lOff = 0;
        if (!TryReadTlv(listSpan, ref lOff, out var bindTag, out var bindSpan) || bindTag != 0x30) return null;

        var bOff = 0;
        if (!TryReadTlv(bindSpan, ref bOff, out var oidTag, out _) || oidTag != 0x06) return null;
        if (!TryReadTlv(bindSpan, ref bOff, out var valTag, out var valSpan)) return null;

        return valTag switch
        {
            0x02 => new SnmpValue.IntegerValue(DecodeSignedInt(valSpan)),
            0x41 or 0x42 or 0x43 => new SnmpValue.IntegerValue(DecodeUnsignedInt(valSpan)),
            0x04 => new SnmpValue.StringValue(DecodePrintableText(valSpan)),
            _ => null // 0x80 noSuchObject, 0x81 noSuchInstance, 0x82 endOfMibView, etc.
        };
    }

    private static string DecodePrintableText(ReadOnlySpan<byte> span)
    {
        var end = span.Length;
        while (end > 0 && span[end - 1] == 0) end--;
        return Encoding.UTF8.GetString(span[..end]).Trim();
    }

    private static byte[] EncodeOid(int[] oid)
    {
        var bytes = new List<byte>(oid.Length + 4);
        if (oid.Length >= 2)
        {
            bytes.Add((byte)(oid[0] * 40 + oid[1]));
            for (var i = 2; i < oid.Length; i++)
                WriteBase128(bytes, oid[i]);
        }
        return bytes.ToArray();
    }

    private static void WriteBase128(List<byte> target, int value)
    {
        if (value == 0)
        {
            target.Add(0);
            return;
        }
        var temp = new Stack<byte>();
        var v = (uint)value;
        temp.Push((byte)(v & 0x7F));
        v >>= 7;
        while (v > 0)
        {
            temp.Push((byte)((v & 0x7F) | 0x80));
            v >>= 7;
        }
        while (temp.Count > 0) target.Add(temp.Pop());
    }

    private static byte[] EncodeInt(int value)
    {
        var raw = new[]
        {
            (byte)((value >> 24) & 0xFF),
            (byte)((value >> 16) & 0xFF),
            (byte)((value >> 8) & 0xFF),
            (byte)(value & 0xFF)
        };
        var start = 0;
        while (start < 3 && ((raw[start] == 0x00 && (raw[start + 1] & 0x80) == 0)
                             || (raw[start] == 0xFF && (raw[start + 1] & 0x80) != 0)))
            start++;
        return raw[start..];
    }

    private static long DecodeSignedInt(ReadOnlySpan<byte> span)
    {
        if (span.Length == 0) return 0;
        long result = (span[0] & 0x80) != 0 ? -1 : 0;
        foreach (var b in span) result = (result << 8) | b;
        return result;
    }

    private static long DecodeUnsignedInt(ReadOnlySpan<byte> span)
    {
        long result = 0;
        foreach (var b in span) result = (result << 8) | b;
        return result;
    }

    private static byte[] WrapTlv(byte tag, byte[] content)
    {
        var lenBytes = EncodeLength(content.Length);
        var output = new byte[1 + lenBytes.Length + content.Length];
        output[0] = tag;
        Buffer.BlockCopy(lenBytes, 0, output, 1, lenBytes.Length);
        Buffer.BlockCopy(content, 0, output, 1 + lenBytes.Length, content.Length);
        return output;
    }

    private static byte[] EncodeLength(int length)
    {
        if (length < 0x80) return [(byte)length];
        if (length <= 0xFF) return [0x81, (byte)length];
        if (length <= 0xFFFF) return [0x82, (byte)(length >> 8), (byte)(length & 0xFF)];
        return [0x83, (byte)(length >> 16), (byte)((length >> 8) & 0xFF), (byte)(length & 0xFF)];
    }

    private static bool TryReadTlv(ReadOnlySpan<byte> data, ref int offset, out byte tag, out ReadOnlySpan<byte> value)
    {
        tag = 0;
        value = default;
        if (offset + 2 > data.Length) return false;
        tag = data[offset++];
        var firstLen = data[offset++];
        int length;
        if ((firstLen & 0x80) == 0)
        {
            length = firstLen;
        }
        else
        {
            var byteCount = firstLen & 0x7F;
            if (byteCount == 0 || byteCount > 4 || offset + byteCount > data.Length) return false;
            length = 0;
            for (var i = 0; i < byteCount; i++) length = (length << 8) | data[offset++];
        }
        if (length < 0 || offset + length > data.Length) return false;
        value = data.Slice(offset, length);
        offset += length;
        return true;
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var total = parts.Sum(p => p.Length);
        var result = new byte[total];
        var pos = 0;
        foreach (var part in parts)
        {
            Buffer.BlockCopy(part, 0, result, pos, part.Length);
            pos += part.Length;
        }
        return result;
    }

    private abstract record SnmpValue
    {
        public sealed record IntegerValue(long Value) : SnmpValue;
        public sealed record StringValue(string Value) : SnmpValue;
    }
}
