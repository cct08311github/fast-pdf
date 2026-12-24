// A small stand-in for Outlook and File Explorer: a window with a preview pane that loads a preview handler the way they do.
// tools/check-preview.ps1 compiles it with the C# 5 compiler of Windows PowerShell, once as a 64-bit and once as a 32-bit program.
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Windows.Forms;

public static class PreviewHost
{
    [StructLayout(LayoutKind.Sequential)] public struct Area { public int Left, Top, Right, Bottom; }

    [ComImport, Guid("b824b49d-22ac-4161-ac8a-9916e8fa3f7f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IInitializeWithStream { void Initialize(IStream stream, uint mode); }

    [ComImport, Guid("8895b1c6-b41f-4c1c-a562-0d564250836f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPreviewHandler
    {
        void SetWindow(IntPtr parent, ref Area area);
        void SetRect(ref Area area);
        void DoPreview();
        void Unload();
        void SetFocus();
        void QueryFocus(out IntPtr window);
        [PreserveSig] int TranslateAccelerator(IntPtr message);
    }

    [ComImport, Guid("00000114-0000-0000-c000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IOleWindow { void GetWindow(out IntPtr window); void ContextSensitiveHelp(int enter); }

    [DllImport("ole32", PreserveSig = false)]
    static extern void CoCreateInstance([In] ref Guid type, IntPtr outer, uint context, [In] ref Guid id, [MarshalAs(UnmanagedType.IUnknown)] out object result);
    [DllImport("shlwapi", CharSet = CharSet.Unicode, PreserveSig = false)]
    static extern void SHCreateStreamOnFileEx(string file, uint mode, uint attributes, bool create, IntPtr template, out IStream stream);
    [DllImport("user32")] static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr w, IntPtr l);
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32")] static extern bool SetProcessDPIAware();

    [DllImport("kernel32")] static extern IntPtr OpenProcess(uint access, bool inherit, uint process);
    [DllImport("advapi32")] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32")] static extern bool GetTokenInformation(IntPtr token, int kind, IntPtr buffer, int size, out int needed);

    /// <summary>4096 is low, 8192 is an ordinary program, 12288 is an administrator.</summary>
    static int Level(uint process)
    {
        const uint queryLimited = 0x1000, query = 8;
        const int integrity = 25, size = 256;
        IntPtr token;
        if (!OpenProcessToken(OpenProcess(queryLimited, false, process), query, out token)) return -1;
        var buffer = Marshal.AllocHGlobal(size);
        int needed;
        if (!GetTokenInformation(token, integrity, buffer, size, out needed)) return -1;
        var id = new System.Security.Principal.SecurityIdentifier(Marshal.ReadIntPtr(buffer));
        return int.Parse(id.Value.Substring(id.Value.LastIndexOf('-') + 1));
    }

    static Form form;
    static Panel pane;

    public static void Run(string handler, string[] files, string folder)
    {
        SetProcessDPIAware();
        form = new Form { Width = 640, Height = 860, TopMost = true, StartPosition = FormStartPosition.Manual, Location = new Point(20, 20), Text = "Preview host" };
        pane = new Panel { Dock = DockStyle.Fill, BackColor = Color.White };
        form.Controls.Add(pane);
        form.Show();
        Pump(300);
        foreach (var file in files) Preview(new Guid(handler), file, folder);
        form.Close();
    }

    static void Preview(Guid type, string file, string folder)
    {
        var name = Path.GetFileNameWithoutExtension(file) + (IntPtr.Size == 4 ? "-32" : "-64");
        var copy = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".pdf");
        File.Copy(file, copy);
        var clock = Stopwatch.StartNew();
        object instance;
        var unknown = new Guid("00000000-0000-0000-c000-000000000046");
        const uint localServer = 4;
        CoCreateInstance(ref type, IntPtr.Zero, localServer, ref unknown, out instance);
        var created = clock.ElapsedMilliseconds;
        IStream stream;
        SHCreateStreamOnFileEx(copy, 0x20, 0, false, IntPtr.Zero, out stream);
        ((IInitializeWithStream)instance).Initialize(stream, 0);
        Marshal.ReleaseComObject(stream);
        var preview = (IPreviewHandler)instance;
        var area = new Area { Right = pane.ClientSize.Width, Bottom = pane.ClientSize.Height };
        preview.SetWindow(pane.Handle, ref area);
        preview.SetRect(ref area);
        preview.DoPreview();
        var first = -1L;
        for (var i = 0; i < 200 && first < 0; i++)
        {
            Pump(10);
            // A message is much less text than a page.
            if (Dark(Picture()) > (name.StartsWith("broken") ? 40 : 150)) first = clock.ElapsedMilliseconds;
        }
        if (first < 0) { Picture().Save(Path.Combine(folder, name + "-empty.png"), ImageFormat.Png); throw new Exception(name + ": nothing appeared."); }
        Pump(400);
        var start = Picture();
        start.Save(Path.Combine(folder, name + ".png"), ImageFormat.Png);

        IntPtr window;
        ((IOleWindow)instance).GetWindow(out window);
        uint process;
        GetWindowThreadProcessId(window, out process);
        Console.WriteLine("{0}: handler ready after {1} ms, content after {2} ms, shown by {3} ({4}), rights level {5}", name, created, first, Process.GetProcessById((int)process).ProcessName, process, Level(process));

        if (name.StartsWith("big"))
        {
            for (var i = 0; i < 5; i++) SendMessage(window, 0x20A, (IntPtr)(-120 << 16), IntPtr.Zero);
            Pump(400);
            var scrolled = Picture();
            Expect(Different(start, scrolled), "The wheel does nothing.");
            SendMessage(window, 0x100, (IntPtr)0x23, IntPtr.Zero);
            Pump(600);
            var end = Picture();
            end.Save(Path.Combine(folder, name + "-end.png"), ImageFormat.Png);
            Expect(Different(scrolled, end), "The End key does nothing.");
            SendMessage(window, 0x20A, (IntPtr)((240 << 16) | 8), IntPtr.Zero);
            Pump(400);
            Picture().Save(Path.Combine(folder, name + "-zoomed.png"), ImageFormat.Png);
            area.Right /= 2;
            preview.SetRect(ref area);
            Pump(400);
            Picture().Save(Path.Combine(folder, name + "-narrow.png"), ImageFormat.Png);
            // Fast scrolling through the whole document, to find crashes and slow answers.
            var slowest = 0L;
            for (var i = 0; i < 300; i++)
            {
                var step = Stopwatch.StartNew();
                SendMessage(window, 0x115, (IntPtr)(i < 150 ? 2 : 3), IntPtr.Zero);
                slowest = Math.Max(slowest, step.ElapsedMilliseconds);
                if (i % 10 == 0) Pump(5);
            }
            Console.WriteLine("{0}: 300 fast page steps, slowest answer {1} ms", name, slowest);
            Pump(300);
            Expect(Dark(Picture()) > 100, "Nothing is shown after fast scrolling.");
        }

        clock.Restart();
        preview.Unload();
        Console.WriteLine("{0}: closed in {1} ms", name, clock.ElapsedMilliseconds);
        // The file must be free now. This fails when the handler still holds the stream.
        File.Delete(copy);
        Expect(!File.Exists(copy), "The file is still in use after the preview was closed.");
        Marshal.FinalReleaseComObject(instance);
        Pump(50);
    }

    /// <summary>Selecting files quickly in a list closes each preview while it is still loading.</summary>
    public static void Hurry(string handler, string[] files, int rounds)
    {
        form = new Form { Width = 640, Height = 860 };
        pane = new Panel { Dock = DockStyle.Fill };
        form.Controls.Add(pane);
        form.Show();
        var type = new Guid(handler);
        var unknown = new Guid("00000000-0000-0000-c000-000000000046");
        var random = new Random(7);
        var slowest = 0L;
        var gone = 0;
        for (var i = 0; i < rounds; i++)
        {
            object instance;
            IStream stream;
            SHCreateStreamOnFileEx(files[i % files.Length], 0x20, 0, false, IntPtr.Zero, out stream);
            try
            {
                CoCreateInstance(ref type, IntPtr.Zero, 4, ref unknown, out instance);
                ((IInitializeWithStream)instance).Initialize(stream, 0);
            }
            catch (COMException e)
            {
                // Windows ends the process of the last preview at the moment that the next one starts. A crash of that
                // process gives the same error, so check-preview.ps1 also looks for crashes.
                Console.WriteLine("Number {0}: the process was gone when the preview started ({1:X8})", i, e.ErrorCode);
                gone++;
                continue;
            }
            // The same, when the process ends after making the object and before its first use.
            catch (InvalidCastException e)
            {
                if (!e.Message.Contains("0x800706BA")) throw;
                Console.WriteLine("Number {0}: the process was gone before the first use", i);
                gone++;
                continue;
            }
            var preview = (IPreviewHandler)instance;
            var area = new Area { Right = 600, Bottom = 800 };
            preview.SetWindow(pane.Handle, ref area);
            preview.DoPreview();
            Pump(random.Next(0, 40));
            var clock = Stopwatch.StartNew();
            if (i % 5 != 4) preview.Unload();
            if (clock.ElapsedMilliseconds > 300) Console.WriteLine("Slow close: number {0}, {1}, {2} ms", i, Path.GetFileName(files[i % files.Length]), clock.ElapsedMilliseconds);
            slowest = Math.Max(slowest, clock.ElapsedMilliseconds);
            Marshal.FinalReleaseComObject(instance);
            Marshal.FinalReleaseComObject(stream);
        }
        Console.WriteLine("{0} files clicked quickly, slowest close {1} ms", rounds, slowest);
        Expect(slowest < 500, "Closing a preview takes too long.");
        Expect(gone <= rounds / 20, "Too many previews did not start.");
        form.Close();
    }

    static void Expect(bool good, string problem) { if (!good) throw new Exception(problem); }

    static void Pump(int milliseconds)
    {
        var clock = Stopwatch.StartNew();
        do { Application.DoEvents(); System.Threading.Thread.Sleep(2); } while (clock.ElapsedMilliseconds < milliseconds);
    }

    static Bitmap Picture()
    {
        var picture = new Bitmap(pane.Width, pane.Height);
        using (var g = Graphics.FromImage(picture)) g.CopyFromScreen(pane.PointToScreen(Point.Empty), Point.Empty, pane.Size);
        return picture;
    }

    // Leaves out the edges, where the scroll bar and the page number are.
    static int Dark(Bitmap picture)
    {
        var count = 0;
        for (var y = 0; y < picture.Height * 8 / 10; y += 2)
            for (var x = 0; x < picture.Width - 40; x += 2)
                if (picture.GetPixel(x, y).GetBrightness() < 0.5) count++;
        return count;
    }

    static bool Different(Bitmap one, Bitmap other)
    {
        var count = 0;
        for (var y = 0; y < one.Height * 8 / 10; y += 3)
            for (var x = 0; x < one.Width - 40; x += 3)
                if (one.GetPixel(x, y) != other.GetPixel(x, y)) count++;
        return count > 100;
    }
}
