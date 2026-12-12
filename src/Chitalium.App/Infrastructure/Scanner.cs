using System.Runtime.InteropServices;
using Chitalium.Core;

namespace Chitalium.App.Infrastructure;

/// <summary>
/// Сканиране чрез Windows Image Acquisition (WIA) – вграденият в Windows интерфейс към скенерите.
/// Работи с всеки скенер или мултифункционално устройство с драйвер за Windows.
/// </summary>
public static class Scanner
{
    private const string JpegFormat = "{B96B3CAE-0728-11D3-9D7B-0000F81EF32E}";
    private const int WiaNoDevice = unchecked((int)0x80210015);
    private const int WiaOffline = unchecked((int)0x80210005);
    private const int WiaPaperEmpty = unchecked((int)0x80210003);
    private const int WiaBusy = unchecked((int)0x80210006);

    /// <summary>Сканира една страница с прозореца за сканиране на Windows. Връща пътя до изображението или null при отказ.</summary>
    public static string? ScanPage(string folder)
    {
        var type = Type.GetTypeFromProgID("WIA.CommonDialog")
                   ?? throw new ValidationException("Услугата за сканиране на Windows (WIA) не е налична на този компютър.");
        dynamic? dialog = null;
        try
        {
            dialog = Activator.CreateInstance(type)!;
            // DeviceType 1 = скенер, Intent 1 = цветно, Bias 131072 = по-добро качество; CancelError=false – при отказ връща null.
            dynamic? image = dialog.ShowAcquireImage(1, 1, 131072, JpegFormat, false, true, false);
            if (image is null) return null;
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"page-{Guid.NewGuid():N}.jpg");
            image.SaveFile(path);
            Marshal.FinalReleaseComObject(image);
            return path;
        }
        catch (COMException ex)
        {
            throw new ValidationException(ex.HResult switch
            {
                WiaNoDevice => "Не е намерен скенер. Проверете дали е включен и добавен в Windows (Настройки → Bluetooth и устройства → Принтери и скенери).",
                WiaOffline => "Скенерът не е свързан. Включете го и опитайте отново.",
                WiaPaperEmpty => "Няма поставен лист в подаващото устройство на скенера.",
                WiaBusy => "Скенерът е зает. Изчакайте и опитайте отново.",
                _ => "Сканирането не успя: " + ex.Message
            });
        }
        finally
        {
            if (dialog is not null) Marshal.FinalReleaseComObject(dialog);
        }
    }
}
