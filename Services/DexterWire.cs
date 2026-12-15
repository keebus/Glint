using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text;
using Packet = System.Collections.Generic.Dictionary<string, object?>;

namespace Glint.Services;

// MessagePack types used by Dexter protocol 106. Incoming replies are small;
// only outgoing observations contain images.
internal sealed class DexterWire(ClientWebSocket socket)
{
    private readonly byte[] _incoming = new byte[32 * 1024];

    internal async Task SendAsync(string type, Packet fields, CancellationToken ct)
    {
        fields.Add("type", type);
        using var buffer = new MemoryStream();
        Write(buffer, fields);
        await socket.SendAsync(buffer.GetBuffer().AsMemory(0, (int)buffer.Length),
            WebSocketMessageType.Binary, endOfMessage: true, ct);
    }

    internal async Task<Packet> ExpectAsync(string type, CancellationToken ct)
    {
        while (true)
        {
            int count = 0;
            ValueWebSocketReceiveResult result;
            do
            {
                if (count == _incoming.Length) throw new InvalidDataException("Dexter reply is too large.");
                result = await socket.ReceiveAsync(_incoming.AsMemory(count), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                    throw new InvalidDataException($"Dexter closed the connection ({(int?)socket.CloseStatus}): {socket.CloseStatusDescription}");
                if (result.MessageType != WebSocketMessageType.Binary)
                    throw new InvalidDataException("Dexter replies must be binary.");
                count += result.Count;
            } while (!result.EndOfMessage);

            var message = Decode(_incoming.AsSpan(0, count));
            var received = Get<string>(message, "type");
            if (received == type) return message;
            if (received is "obs_ack" or "keepalive") continue;
            if (received == "view_refused") throw new InvalidDataException(Get<string>(message, "reason"));
            throw new InvalidDataException($"Expected Dexter {type}, received {received}.");
        }
    }

    internal static T Get<T>(Packet packet, string key) => packet.GetValueOrDefault(key) is T value
        ? value : throw new InvalidDataException($"Invalid Dexter field '{key}'.");

    internal static double Number(object? value) => value switch
    {
        int integer => integer,
        double number when double.IsFinite(number) => number,
        _ => throw new InvalidDataException("Invalid Dexter numeric value."),
    };

    private static void Write(Stream stream, object value)
    {
        switch (value)
        {
            case Packet map when map.Count < 16:
                stream.WriteByte((byte)(0x80 | map.Count));
                foreach (var (key, item) in map)
                {
                    Write(stream, key);
                    Write(stream, item!);
                }
                break;
            case string text:
                var utf8 = Encoding.UTF8.GetBytes(text);
                WriteSize(stream, 0xdb, utf8.Length);
                stream.Write(utf8);
                break;
            case byte[] binary:
                WriteSize(stream, 0xc6, binary.Length);
                stream.Write(binary);
                break;
            case int integer:
                WriteSize(stream, 0xd2, integer);
                break;
            case bool flag:
                stream.WriteByte(flag ? (byte)0xc3 : (byte)0xc2);
                break;
            case double number:
                Span<byte> floating = stackalloc byte[9];
                floating[0] = 0xcb;
                BinaryPrimitives.WriteDoubleBigEndian(floating[1..], number);
                stream.Write(floating);
                break;
            case Array array when array.Length < 16:
                stream.WriteByte((byte)(0x90 | array.Length));
                foreach (var item in array) Write(stream, item!);
                break;
            default:
                throw new InvalidDataException("Unsupported Dexter request value.");
        }
    }

    private static void WriteSize(Stream stream, byte code, int value)
    {
        Span<byte> bytes = stackalloc byte[5];
        bytes[0] = code;
        BinaryPrimitives.WriteInt32BigEndian(bytes[1..], value);
        stream.Write(bytes);
    }

    private static Packet Decode(ReadOnlySpan<byte> bytes)
    {
        var value = Read(ref bytes, 0);
        return value is Packet map && bytes.IsEmpty ? map : throw new InvalidDataException("Invalid Dexter reply.");
    }

    private static object? Read(ref ReadOnlySpan<byte> bytes, int depth)
    {
        if (depth > 8) throw new InvalidDataException("Dexter reply is nested too deeply.");
        byte code = Take(ref bytes, 1)[0];
        if (code < 0x80) return (int)code;
        if (code >= 0xe0) return (int)unchecked((sbyte)code);
        if ((code & 0xe0) == 0xa0) return Encoding.UTF8.GetString(Take(ref bytes, code & 31));

        int length = code switch
        {
            >= 0x80 and < 0xa0 => code & 15,
            0xd9 => Take(ref bytes, 1)[0],
            0xda or 0xdc or 0xde => BinaryPrimitives.ReadUInt16BigEndian(Take(ref bytes, 2)),
            0xdb or 0xdd or 0xdf => BinaryPrimitives.ReadInt32BigEndian(Take(ref bytes, 4)),
            _ => 0,
        };
        if (length < 0 || length > bytes.Length) throw new InvalidDataException("Truncated Dexter reply.");

        switch (code)
        {
            case >= 0x80 and < 0x90 or 0xde or 0xdf:
                var map = new Packet();
                for (int i = 0; i < length; i++)
                {
                    if (Read(ref bytes, depth + 1) is not string key)
                        throw new InvalidDataException("A Dexter reply key must be a string.");
                    map.Add(key, Read(ref bytes, depth + 1));
                }
                return map;
            case >= 0x90 and < 0xa0 or 0xdc or 0xdd:
                var array = new object?[length];
                for (int i = 0; i < length; i++) array[i] = Read(ref bytes, depth + 1);
                return array;
            case 0xd9 or 0xda or 0xdb: return Encoding.UTF8.GetString(Take(ref bytes, length));
            case 0xc0: return null;
            case 0xc2: return false;
            case 0xc3: return true;
            case 0xca: return (double)BinaryPrimitives.ReadSingleBigEndian(Take(ref bytes, 4));
            case 0xcb: return BinaryPrimitives.ReadDoubleBigEndian(Take(ref bytes, 8));
            case 0xcc: return (int)Take(ref bytes, 1)[0];
            case 0xcd: return (int)BinaryPrimitives.ReadUInt16BigEndian(Take(ref bytes, 2));
            case 0xce or 0xd2: return BinaryPrimitives.ReadInt32BigEndian(Take(ref bytes, 4));
            case 0xd0: return (int)unchecked((sbyte)Take(ref bytes, 1)[0]);
            case 0xd1: return (int)BinaryPrimitives.ReadInt16BigEndian(Take(ref bytes, 2));
            default: throw new InvalidDataException($"Unsupported Dexter reply code 0x{code:X2}.");
        }
    }

    private static ReadOnlySpan<byte> Take(ref ReadOnlySpan<byte> bytes, int count)
    {
        if (count > bytes.Length) throw new InvalidDataException("Truncated Dexter reply.");
        var part = bytes[..count];
        bytes = bytes[count..];
        return part;
    }
}
