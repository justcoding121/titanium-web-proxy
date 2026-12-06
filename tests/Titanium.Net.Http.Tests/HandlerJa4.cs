using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace Titanium.Net.Http.Tests;

internal static class HandlerJa4
{
    internal static string Fingerprint(ReadOnlySpan<byte> record)
    {
        ReadOnlySpan<byte> handshake = Handshake(record);
        int version = ReadU16(handshake, 4);
        int sessionLength = handshake[38];
        int pos = 39 + sessionLength;
        int cipherBytes = ReadU16(handshake, pos);
        ReadOnlySpan<byte> ciphers = handshake.Slice(pos + 2, cipherBytes);
        pos += 2 + cipherBytes;
        pos += 1 + handshake[pos];
        int extensionBytes = ReadU16(handshake, pos);
        ReadOnlySpan<byte> extensions = handshake.Slice(pos + 2, extensionBytes);
        var cipherList = new List<ushort>();
        for (int i = 0; i + 1 < ciphers.Length; i += 2)
        {
            ushort cipher = ReadU16(ciphers, i);
            if (!IsGrease(cipher))
            {
                cipherList.Add(cipher);
            }
        }

        var extensionList = new List<ushort>();
        var signatures = new List<ushort>();
        bool sni = false;
        string alpn = "00";
        int offset = 0;
        while (offset + 4 <= extensions.Length)
        {
            ushort type = ReadU16(extensions, offset);
            int bodyLength = ReadU16(extensions, offset + 2);
            ReadOnlySpan<byte> body = extensions.Slice(offset + 4, bodyLength);
            offset += 4 + bodyLength;
            if (IsGrease(type))
            {
                continue;
            }

            extensionList.Add(type);
            if (type == 0)
            {
                sni = true;
            }
            else if (type == 16)
            {
                alpn = Alpn(body);
            }
            else if (type == 43)
            {
                version = HighestVersion(body, version);
            }
            else if (type == 13)
            {
                signatures.AddRange(ReadList16(body));
            }
        }

        string versionText = version switch
        {
            0x0304 => "13",
            0x0303 => "12",
            0x0302 => "11",
            0x0301 => "10",
            0x0300 => "s3",
            0x0002 => "s2",
            _ => "00",
        };
        return "t" + versionText + (sni ? "d" : "i") + Math.Min(cipherList.Count, 99).ToString("00") + Math.Min(extensionList.Count, 99).ToString("00") + alpn
            + "_" + HashCiphers(cipherList) + "_" + HashExtensions(extensionList, signatures);
    }

    private static ReadOnlySpan<byte> Handshake(ReadOnlySpan<byte> record)
    {
        if (record.Length < 5 || record[0] != 22)
        {
            throw new InvalidOperationException("The record is not a ClientHello.");
        }

        int length = ReadU16(record, 3);
        if (record.Length < 5 + length || length < 44 || record[5] != 1)
        {
            throw new InvalidOperationException("The record is not a ClientHello.");
        }

        return record.Slice(5, length);
    }

    private static string HashCiphers(List<ushort> ciphers)
    {
        ciphers.Sort();
        return Truncate(HexList(ciphers));
    }

    private static string HashExtensions(List<ushort> extensions, List<ushort> signatures)
    {
        extensions.RemoveAll(type => type is 0 or 16);
        extensions.Sort();
        if (extensions.Count == 0 && signatures.Count == 0)
        {
            return "000000000000";
        }

        string text = HexList(extensions);
        if (signatures.Count > 0)
        {
            text = text.Length == 0 ? HexList(signatures) : text + "_" + HexList(signatures);
        }

        return Truncate(text);
    }

    private static string Truncate(string text)
    {
        if (text.Length == 0)
        {
            return "000000000000";
        }

        byte[] hash = SHA256.HashData(Encoding.ASCII.GetBytes(text));
        return Convert.ToHexString(hash)[..12].ToLowerInvariant();
    }

    private static string HexList(List<ushort> values)
    {
        var text = new StringBuilder();
        for (int i = 0; i < values.Count; i++)
        {
            if (i > 0)
            {
                text.Append(',');
            }

            text.Append(values[i].ToString("x4"));
        }

        return text.ToString();
    }

    private static int HighestVersion(ReadOnlySpan<byte> body, int fallback)
    {
        if (body.IsEmpty)
        {
            return fallback;
        }

        int count = body[0];
        int best = 0;
        for (int i = 0; i < count && 1 + (i * 2) + 1 < body.Length; i++)
        {
            ushort version = ReadU16(body, 1 + (i * 2));
            if (!IsGrease(version) && version > best)
            {
                best = version;
            }
        }

        return best == 0 ? fallback : best;
    }

    private static string Alpn(ReadOnlySpan<byte> body)
    {
        if (body.Length < 3)
        {
            return "00";
        }

        int list = ReadU16(body, 0);
        if (list < 1 || body.Length < 2 + list)
        {
            return "00";
        }

        int nameLength = body[2];
        if (nameLength == 0 || 3 + nameLength > body.Length)
        {
            return "00";
        }

        ReadOnlySpan<byte> name = body.Slice(3, nameLength);
        if (name.Length == 1 && IsAlphaNumeric(name[0]))
        {
            return string.Concat((char)name[0], (char)name[0]);
        }

        if (IsAlphaNumeric(name[0]) && IsAlphaNumeric(name[^1]))
        {
            return string.Concat((char)name[0], (char)name[^1]);
        }

        string hex = Convert.ToHexString(name).ToLowerInvariant();
        return string.Concat(hex[0], hex[^1]);
    }

    private static List<ushort> ReadList16(ReadOnlySpan<byte> body)
    {
        var values = new List<ushort>();
        if (body.Length < 2)
        {
            return values;
        }

        int count = ReadU16(body, 0);
        for (int i = 0; i + 1 < count && 2 + i + 1 < body.Length; i += 2)
        {
            ushort value = ReadU16(body, 2 + i);
            if (!IsGrease(value))
            {
                values.Add(value);
            }
        }

        return values;
    }

    private static bool IsAlphaNumeric(byte value)
    {
        return value is (>= 0x30 and <= 0x39) or (>= 0x41 and <= 0x5A) or (>= 0x61 and <= 0x7A);
    }

    private static bool IsGrease(ushort value)
    {
        return (value & 0x0F0F) == 0x0A0A;
    }

    private static ushort ReadU16(ReadOnlySpan<byte> bytes, int offset)
    {
        return (ushort)((bytes[offset] << 8) | bytes[offset + 1]);
    }
}
