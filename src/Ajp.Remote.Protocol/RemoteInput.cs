using System.Buffers.Binary;

namespace Ajp.Remote.Protocol;

public enum PointerButtonKind : byte
{
    Left = 1,
    Right = 2,
    Middle = 3,
    Back = 4,
    Forward = 5
}

/// <summary>Input requested by the technician. Coordinates are normalized to 0–65535 over the shared monitor.</summary>
public abstract record RemoteInputEvent;

/// <summary>Replaceable movement; the sequence lets the receiver discard events that arrive out of order.</summary>
public sealed record PointerMove(uint Sequence, ushort X, ushort Y) : RemoteInputEvent;

/// <summary>Carries its own position because movement travels on a different, unordered channel.</summary>
public sealed record PointerButton(PointerButtonKind Button, bool IsPressed, ushort X, ushort Y) : RemoteInputEvent;

public sealed record PointerWheel(short Delta, bool IsHorizontal) : RemoteInputEvent;

public sealed record KeyboardKey(ushort VirtualKey, bool IsPressed) : RemoteInputEvent;

/// <summary>Fixed-size binary input messages: version(1) kind(1) body. Anything malformed is rejected.</summary>
public static class RemoteInputCodec
{
    public const byte Version = 1;
    private const byte MoveKind = 1;
    private const byte ButtonKind = 2;
    private const byte WheelKind = 3;
    private const byte KeyKind = 4;
    private const int MaximumWheelDelta = 120 * 20;

    public static byte[] Encode(RemoteInputEvent input)
    {
        ArgumentNullException.ThrowIfNull(input);
        byte[] message;
        switch (input)
        {
            case PointerMove move:
                message = Create(MoveKind, 10);
                BinaryPrimitives.WriteUInt32BigEndian(message.AsSpan(2), move.Sequence);
                BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(6), move.X);
                BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(8), move.Y);
                break;
            case PointerButton button:
                message = Create(ButtonKind, 8);
                message[2] = (byte)button.Button;
                message[3] = button.IsPressed ? (byte)1 : (byte)0;
                BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(4), button.X);
                BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(6), button.Y);
                break;
            case PointerWheel wheel:
                message = Create(WheelKind, 5);
                BinaryPrimitives.WriteInt16BigEndian(message.AsSpan(2), wheel.Delta);
                message[4] = wheel.IsHorizontal ? (byte)1 : (byte)0;
                break;
            case KeyboardKey key:
                message = Create(KeyKind, 5);
                BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(2), key.VirtualKey);
                message[4] = key.IsPressed ? (byte)1 : (byte)0;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(input));
        }

        return message;
    }

    /// <summary>Returns false for any unknown version, kind, length or value; never throws on peer data.</summary>
    public static bool TryDecode(ReadOnlySpan<byte> message, out RemoteInputEvent? input)
    {
        input = null;
        if (message.Length < 2 || message[0] != Version)
        {
            return false;
        }

        switch (message[1])
        {
            case MoveKind when message.Length == 10:
                input = new PointerMove(
                    BinaryPrimitives.ReadUInt32BigEndian(message[2..]),
                    BinaryPrimitives.ReadUInt16BigEndian(message[6..]),
                    BinaryPrimitives.ReadUInt16BigEndian(message[8..]));
                return true;
            case ButtonKind when message.Length == 8 && message[2] is >= 1 and <= 5 && message[3] <= 1:
                input = new PointerButton(
                    (PointerButtonKind)message[2],
                    message[3] == 1,
                    BinaryPrimitives.ReadUInt16BigEndian(message[4..]),
                    BinaryPrimitives.ReadUInt16BigEndian(message[6..]));
                return true;
            case WheelKind when message.Length == 5 && message[4] <= 1:
                var delta = BinaryPrimitives.ReadInt16BigEndian(message[2..]);
                if (delta is 0 or < -MaximumWheelDelta or > MaximumWheelDelta)
                {
                    return false;
                }

                input = new PointerWheel(delta, message[4] == 1);
                return true;
            case KeyKind when message.Length == 5 && message[4] <= 1:
                var virtualKey = BinaryPrimitives.ReadUInt16BigEndian(message[2..]);
                if (virtualKey is < 0x08 or > 0xFE)
                {
                    return false;
                }

                input = new KeyboardKey(virtualKey, message[4] == 1);
                return true;
            default:
                return false;
        }
    }

    private static byte[] Create(byte kind, int length)
    {
        var message = new byte[length];
        message[0] = Version;
        message[1] = kind;
        return message;
    }
}
