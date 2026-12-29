// A switch on the GPIO header, read through the GPIO character device of the kernel
// (uAPI v2, include/uapi/linux/gpio.h). No library needed, works on Raspberry Pi 3 to 5.

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Paneo.Device.Core;

/// <summary>Triggers once when the switch was held long enough.</summary>
public sealed class HoldDetector(TimeSpan hold)
{
    // A switch which is already closed at the start does not count, else a stuck one resets forever.
    bool _armed;
    DateTimeOffset? _since;

    public bool Update(bool pressed, DateTimeOffset now)
    {
        if (!pressed)
        {
            _armed = true;
            _since = null;
            return false;
        }
        if (!_armed)
            return false;
        _since ??= now;
        if (now - _since < hold)
            return false;
        _armed = false;
        return true;
    }
}

/// <summary>One input with the internal pull-up: pressed = the pin is connected to GND.</summary>
[SupportedOSPlatform("linux")]
public sealed class GpioInput : IDisposable
{
    const nuint GetChipInfo = 0x8044B401;
    const nuint GetLine = 0xC250B407;
    const nuint GetValues = 0xC010B40E;
    const ulong ActiveLow = 1 << 1;
    const ulong Input = 1 << 2;
    const ulong PullUp = 1 << 8;

    [DllImport("libc", SetLastError = true)] static extern int ioctl(SafeFileHandle fd, nuint request, byte[] argument);

    readonly SafeFileHandle _line;

    GpioInput(SafeFileHandle line) => _line = line;

    /// <param name="pin">BCM number (GPIO17), not the position on the header.</param>
    public static GpioInput Open(int pin)
    {
        using var chip = OpenHeaderChip();

        // struct gpio_v2_line_request
        var request = new byte[592];
        BinaryPrimitives.WriteUInt32LittleEndian(request, (uint)pin);                          // offsets[0]
        Encoding.ASCII.GetBytes("paneo-device").CopyTo(request, 256);                          // consumer
        BinaryPrimitives.WriteUInt64LittleEndian(request.AsSpan(288), Input | ActiveLow | PullUp); // config.flags
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(560), 1);                      // num_lines
        if (ioctl(chip, GetLine, request) != 0)
            throw new IOException($"cannot use GPIO{pin}: {Marshal.GetLastPInvokeErrorMessage()}");
        var fd = BinaryPrimitives.ReadInt32LittleEndian(request.AsSpan(588));
        return new GpioInput(new SafeFileHandle(fd, ownsHandle: true));
    }

    /// <summary>The chip of the pin header. Its number differs between the models, its name does not.</summary>
    static SafeFileHandle OpenHeaderChip()
    {
        foreach (var path in Directory.GetFiles("/dev", "gpiochip*").Order(StringComparer.Ordinal))
        {
            var chip = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            // struct gpiochip_info: name[32], label[32], lines
            var info = new byte[68];
            if (ioctl(chip, GetChipInfo, info) == 0
                && Encoding.ASCII.GetString(info, 32, 32).StartsWith("pinctrl-", StringComparison.Ordinal))
                return chip;
            chip.Dispose();
        }
        throw new IOException("no GPIO header found (no /dev/gpiochip* of a pin controller)");
    }

    public bool Pressed
    {
        get
        {
            // struct gpio_v2_line_values: bits, mask
            var values = new byte[16];
            values[8] = 1;
            if (ioctl(_line, GetValues, values) != 0)
                throw new IOException($"cannot read GPIO: {Marshal.GetLastPInvokeErrorMessage()}");
            return (values[0] & 1) != 0;
        }
    }

    public void Dispose() => _line.Dispose();
}
