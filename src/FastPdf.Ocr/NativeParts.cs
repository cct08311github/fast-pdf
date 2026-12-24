using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;

namespace FastPdf.Ocr;

/// <summary>
/// Windows comes with an old onnxruntime.dll of its own, and its C++ runtime can be older than the one the new library
/// needs. So both are loaded from our folder by their full names, before anything asks for them by their short names.
/// </summary>
internal static class NativeParts
{
    private const string Library = "onnxruntime.dll";
    private static readonly string[] InOrder = ["vcruntime140.dll", "vcruntime140_1.dll", "msvcp140.dll", "msvcp140_1.dll"];
    private static readonly Lock Gate = new();
    private static bool _ready;

    public static void Load(string folder)
    {
        lock (Gate)
        {
            if (_ready || !OperatingSystem.IsWindows()) return;
            nint library;
            try
            {
                foreach (var name in InOrder) NativeLibrary.Load(Path.Combine(folder, name));
                library = NativeLibrary.Load(Path.Combine(folder, Library));
            }
            catch (Exception e) when (e is DllNotFoundException or BadImageFormatException)
            {
                throw new InvalidOperationException("文字辨識的元件無法載入，請重新解壓縮整個程式資料夾。", e);
            }
            AppContext.SetSwitch("Microsoft.ML.OnnxRuntime.DisableDllImportResolver", true);
            NativeLibrary.SetDllImportResolver(typeof(InferenceSession).Assembly, (string name, Assembly _, DllImportSearchPath? _) =>
                Path.GetFileNameWithoutExtension(name).Equals("onnxruntime", StringComparison.OrdinalIgnoreCase) ? library : 0);
            _ready = true;
        }
    }
}
