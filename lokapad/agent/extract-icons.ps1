# Saves the real Windows icons of the LokaPad apps as PNGs.
# Called by the agent; -Sources is a JSON file: { "steam": ["C:\\...\\steam.exe", ...], ... }
# Each app uses the first candidate that Windows can render.
param(
    [Parameter(Mandatory = $true)][string]$Sources,
    [Parameter(Mandatory = $true)][string]$OutDir,
    [int]$Size = 128
)

Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @'
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

public static class LokaPadIcons
{
    [StructLayout(LayoutKind.Sequential)]
    struct SIZE { public int cx; public int cy; }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    static extern void SHCreateItemFromParsingName(
        string path, IntPtr bindCtx,
        [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory factory);

    [DllImport("gdi32.dll")]
    static extern bool DeleteObject(IntPtr handle);

    const int SIIGBF_BIGGERSIZEOK = 0x1;
    const int SIIGBF_ICONONLY = 0x4;

    public static void Save(string source, string outFile, int size)
    {
        IShellItemImageFactory factory;
        SHCreateItemFromParsingName(source, IntPtr.Zero, typeof(IShellItemImageFactory).GUID, out factory);

        SIZE wanted;
        wanted.cx = size;
        wanted.cy = size;
        IntPtr hbitmap;
        int hr = factory.GetImage(wanted, SIIGBF_ICONONLY | SIIGBF_BIGGERSIZEOK, out hbitmap);
        if (hr != 0) Marshal.ThrowExceptionForHR(hr);

        try
        {
            using (Bitmap raw = Image.FromHbitmap(hbitmap))
            {
                // FromHbitmap drops transparency; re-read the same pixels as premultiplied ARGB.
                Rectangle area = new Rectangle(0, 0, raw.Width, raw.Height);
                BitmapData bits = raw.LockBits(area, ImageLockMode.ReadOnly, raw.PixelFormat);
                try
                {
                    using (Bitmap withAlpha = new Bitmap(bits.Width, bits.Height, bits.Stride, PixelFormat.Format32bppPArgb, bits.Scan0))
                    {
                        withAlpha.Save(outFile, ImageFormat.Png);
                    }
                }
                finally
                {
                    raw.UnlockBits(bits);
                }
            }
        }
        finally
        {
            DeleteObject(hbitmap);
        }
    }
}
'@

$apps = Get-Content -Raw -Encoding UTF8 $Sources | ConvertFrom-Json
foreach ($app in $apps.PSObject.Properties) {
    $target = Join-Path $OutDir ($app.Name + '.png')
    foreach ($candidate in $app.Value) {
        try {
            [LokaPadIcons]::Save($candidate, $target, $Size)
            Write-Output ("ok    " + $app.Name + "  <-  " + $candidate)
            break
        } catch {
            Write-Output ("miss  " + $app.Name + "  <-  " + $candidate + "  (" + $_.Exception.Message + ")")
        }
    }
}
