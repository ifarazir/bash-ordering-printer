using System.Text;

namespace BashPrinterAgent.CardTerminals;

/// <summary>
/// The Behpardakht Mellat PC-POS frame: what the till sends to put an amount on the
/// card reader, and how the reader's answer is read back.
///
/// Behpardakht does not publish this protocol. The layout below follows the open-source
/// implementation at github.com/Aseman-Land/pcpos-payments-protocols (behpardakhtpacket.cpp),
/// rewritten here, not copied. Anything that project does not decode (RRN, card number) is
/// kept as raw tags so it can be read once a real device's answer has been seen.
///
/// Frame: 4 ASCII digits (body length), body, CRC-16/ARC of the body (low byte first).
/// Body: tag-length-value fields, one byte each for tag and length.
/// </summary>
public static class BehpardakhtPacket
{
    private const byte TagAmount = 0xB0;
    private const byte TagOrderId = 0xB1;
    private const byte TagA2 = 0xA2;
    private const byte TagA4 = 0xA4;
    private const byte TagStatus = 0xC0;

    /// <summary>Build the "charge this amount" request.</summary>
    /// <param name="amountRial">Amount in rials, as the reader shows it.</param>
    /// <param name="orderId">Optional reference the reader may print; 0 leaves it out.</param>
    public static byte[] BuildSale(long amountRial, long orderId = 0)
    {
        if (amountRial <= 0)
            throw new ArgumentOutOfRangeException(nameof(amountRial), "Amount must be positive.");

        var body = new List<byte>();

        body.Add(TagAmount);
        AppendBcd(body, amountRial);

        if (orderId > 0)
        {
            body.Add(TagOrderId);
            AppendBcd(body, orderId);
        }

        // Fixed fields the reference implementation always sends. Their meaning is not
        // documented; changing them is not something to try on a live till.
        body.Add(TagA2);
        AppendBcd(body, 1);

        body.Add(TagA4);
        var a4 = Encoding.ASCII.GetBytes("5263");
        body.Add((byte)a4.Length);
        body.AddRange(a4);

        if (body.Count > 9999)
            throw new InvalidOperationException("Body too long for a 4-digit length.");

        var frame = new List<byte>(body.Count + 6);
        frame.AddRange(Encoding.ASCII.GetBytes(body.Count.ToString("D4")));
        frame.AddRange(body);

        var crc = Crc16Arc(body.ToArray());
        frame.Add((byte)(crc & 0xFF));
        frame.Add((byte)(crc >> 8));

        return frame.ToArray();
    }

    /// <summary>Decode the reader's answer. Never throws on a malformed body.</summary>
    public static BehpardakhtResponse Parse(byte[] frame)
    {
        var raw = Convert.ToHexString(frame);

        if (frame.Length < 6)
            return new BehpardakhtResponse(null, null, raw, new Dictionary<string, string>(), CrcOk: false);

        var body = frame.AsSpan(4, frame.Length - 6).ToArray();
        var crcGiven = frame[^2] | (frame[^1] << 8);
        var crcOk = crcGiven == Crc16Arc(body);

        int? status = null;
        long? amount = null;
        var tags = new Dictionary<string, string>();

        for (var i = 0; i + 1 < body.Length;)
        {
            var tag = body[i];
            var size = body[i + 1];
            var start = i + 2;

            if (start + size > body.Length)
                break;

            var value = body.AsSpan(start, size).ToArray();
            tags[tag.ToString("X2")] = Convert.ToHexString(value);

            if (tag == TagStatus)
                status = ParseStatus(value);

            // The amount comes back in the same packed-decimal form it went out in.
            if (tag == TagAmount && long.TryParse(Convert.ToHexString(value), out var a))
                amount = a;

            i = start + size;
        }

        return new BehpardakhtResponse(status, amount, raw, tags, crcOk);
    }

    /// <summary>
    /// The status field as the reference client reads it (atoi): leading ASCII digits, so "00"
    /// and "00\0" are both 0. A value with no digits at all is read as a binary code instead —
    /// all zero bytes are 0 — rather than as atoi's 0 for anything, which would turn an unknown
    /// answer into a success. The raw bytes stay in the tags either way.
    /// </summary>
    private static int? ParseStatus(byte[] value)
    {
        var digits = 0;
        while (digits < value.Length && value[digits] is >= (byte)'0' and <= (byte)'9')
            digits++;

        if (digits > 0)
            return int.TryParse(Encoding.ASCII.GetString(value, 0, digits), out var parsed) ? parsed : null;

        if (value.Length == 0)
            return null;

        if (value.All(b => b == 0))
            return 0;

        return value.Length == 1 ? value[0] : null;
    }

    /// <summary>
    /// Packed decimal: one length byte, then two digits per byte. 120000 → 03 12 00 00.
    /// </summary>
    private static void AppendBcd(List<byte> buffer, long value)
    {
        var digits = value.ToString();
        if (digits.Length % 2 == 1)
            digits = "0" + digits;

        buffer.Add((byte)(digits.Length / 2));
        buffer.AddRange(Convert.FromHexString(digits));
    }

    /// <summary>CRC-16/ARC: reflected 0x8005, init 0. Check value for "123456789" is 0xBB3D.</summary>
    public static ushort Crc16Arc(byte[] data)
    {
        ushort crc = 0;
        foreach (var b in data)
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (ushort)((crc >> 1) ^ 0xA001) : (ushort)(crc >> 1);
        }

        return crc;
    }
}

/// <param name="Status">0 means the card was charged; anything else is a decline or error code.</param>
/// <param name="Amount">The amount the reader says it charged, in rials.</param>
/// <param name="RawHex">The whole frame, kept for the panel and for decoding later.</param>
/// <param name="Tags">Every field in the body, tag → value, both in hex.</param>
public sealed record BehpardakhtResponse(
    int? Status,
    long? Amount,
    string RawHex,
    IReadOnlyDictionary<string, string> Tags,
    bool CrcOk);
