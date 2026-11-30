using System.Buffers.Binary;
using System.Runtime.InteropServices;
using static ScreenCheat.NativeMethods;

namespace ScreenCheat;

/// <summary>
/// Hears, anywhere on the desktop, that a key or mouse button went down or the wheel turned, for the
/// desktop pet to react to. It uses Raw Input with RIDEV_INPUTSINK rather than a hook: Windows hands
/// us a copy while the input goes where it was going anyway, so nothing waits on us and typing can
/// never lag because of it. Which key went down is held only until it comes back up, to tell a new
/// press from auto-repeat; it is never passed on, stored or logged.
/// </summary>
internal sealed class RawInputListener
{
    private const ushort GenericDesktop = 0x01, Mouse = 0x02, Keyboard = 0x06;
    private const ushort RI_KEY_BREAK = 0x01, RI_KEY_E0 = 0x02, RI_KEY_E1 = 0x04;
    private const ushort VK_ESCAPED = 0xFF; // the first half of a two-part key code, not a key of its own
    private const ushort ButtonsDown = 0x0001 | 0x0004 | 0x0010 | 0x0040 | 0x0100; // left, right, middle, 4, 5
    private const ushort WheelsTurned = 0x0400 | 0x0800; // vertical, horizontal

    // RAWINPUT for a keyboard or mouse: the header, then 16 or 24 bytes.
    private const int Capacity = 64;
    private static readonly int HeaderSize = Marshal.SizeOf<RAWINPUTHEADER>();

    private readonly HashSet<uint> _held = []; // keys down now, so a held key's auto-repeat is not another press

    public bool Listening { get; private set; }

    /// <summary>Starts sending WM_INPUT to <paramref name="window"/>. A process has one listener per device type.</summary>
    public void Start(IntPtr window)
    {
        if (!Listening)
            Listening = Register(RIDEV_INPUTSINK, window);
    }

    public void Stop()
    {
        if (Listening)
            Listening = !Register(RIDEV_REMOVE, IntPtr.Zero);
        _held.Clear();
    }

    /// <summary>What a WM_INPUT (its lParam) says happened, or null for what the pet ignores: moves, releases, repeats.</summary>
    public unsafe PetStimulus? Read(IntPtr rawInput)
    {
        byte* buffer = stackalloc byte[Capacity];
        uint size = Capacity;
        uint read = GetRawInputData(rawInput, RID_INPUT, (IntPtr)buffer, ref size, (uint)HeaderSize);
        if (read == uint.MaxValue || read < HeaderSize + 8)
            return null;
        var data = new ReadOnlySpan<byte>(buffer, (int)read);
        ReadOnlySpan<byte> report = data[HeaderSize..];
        return BinaryPrimitives.ReadUInt32LittleEndian(data) switch
        {
            RIM_TYPEKEYBOARD => ReadKey(report),
            RIM_TYPEMOUSE => ReadMouse(report),
            _ => null,
        };
    }

    /// <summary>RAWKEYBOARD: MakeCode, Flags, Reserved, VKey (each a USHORT), then two ULONGs.</summary>
    private PetStimulus? ReadKey(ReadOnlySpan<byte> report)
    {
        ushort scanCode = BinaryPrimitives.ReadUInt16LittleEndian(report);
        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(report[2..]);
        ushort virtualKey = BinaryPrimitives.ReadUInt16LittleEndian(report[6..]);
        if (virtualKey == VK_ESCAPED)
            return null;
        // Scan code plus prefix tells left from right Ctrl and the like; injected keys may have none.
        uint key = scanCode != 0 ? scanCode | (uint)(flags & (RI_KEY_E0 | RI_KEY_E1)) << 8 : 0x10000u | virtualKey;
        if ((flags & RI_KEY_BREAK) != 0)
        {
            _held.Remove(key);
            return null;
        }
        return _held.Add(key) ? PetStimulus.Key : null;
    }

    /// <summary>RAWMOUSE: usFlags, padding, usButtonFlags, usButtonData (each a USHORT), then the movement.</summary>
    private static PetStimulus? ReadMouse(ReadOnlySpan<byte> report)
    {
        ushort buttons = BinaryPrimitives.ReadUInt16LittleEndian(report[4..]);
        if ((buttons & ButtonsDown) != 0)
            return PetStimulus.Click;
        if ((buttons & WheelsTurned) != 0)
            return PetStimulus.Wheel;
        return null; // a plain move: the pet window reads the cursor position itself
    }

    private static bool Register(uint flags, IntPtr window)
    {
        RAWINPUTDEVICE[] devices =
        [
            new() { usUsagePage = GenericDesktop, usUsage = Keyboard, dwFlags = flags, hwndTarget = window },
            new() { usUsagePage = GenericDesktop, usUsage = Mouse, dwFlags = flags, hwndTarget = window },
        ];
        return RegisterRawInputDevices(devices, (uint)devices.Length, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
    }
}
