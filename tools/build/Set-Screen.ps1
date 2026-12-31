# Екран 1920×1080 за тестовете на интерфейса. Машините на GitHub са с различни екрани (понякога 1024×768), а прозорец,
# по-широк от екрана, Windows не допуска – тогава таблиците с право се превъртат и проверката „побира ли се“ няма смисъл.
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class ScreenMode
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        public short SpecVersion, DriverVersion, Size, DriverExtra;
        public int Fields, PositionX, PositionY, Orientation, FixedOutput;
        public short Color, Duplex, YResolution, TTOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FormName;
        public short LogPixels;
        public int BitsPerPel, Width, Height, Flags, Frequency, IcmMethod, IcmIntent, MediaType, DitherType, Reserved1, Reserved2, PanningWidth, PanningHeight;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettingsW(string device, int mode, ref DevMode data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int ChangeDisplaySettingsW(ref DevMode data, int flags);

    public static DevMode Current()
    {
        var m = new DevMode { Size = (short)Marshal.SizeOf(typeof(DevMode)) };
        EnumDisplaySettingsW(null, -1, ref m);
        return m;
    }

    public static int Set(int width, int height)
    {
        var m = Current();
        m.Width = width; m.Height = height; m.Fields = 0x80000 | 0x100000;
        return ChangeDisplaySettingsW(ref m, 0);
    }
}
'@
$before = [ScreenMode]::Current()
$result = [ScreenMode]::Set(1920, 1080)
$after = [ScreenMode]::Current()
Write-Host "Екран: $($before.Width)×$($before.Height) → $($after.Width)×$($after.Height) (код $result)"
if ($after.Width -lt 1366) {
  Write-Host "::warning::Екранът е само $($after.Width)×$($after.Height). Дали таблиците се побират при 1366×768, този път не е проверено."
}
