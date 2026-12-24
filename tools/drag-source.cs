// A small stand-in for Outlook: a window from which attachments are dragged with the real mouse pointer. Like Outlook, it
// offers names and contents, not files on a disk. tools/check-drop.ps1 compiles it with the C# 5 compiler of Windows PowerShell.
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading;
using System.Windows.Forms;

public static class DragSource
{
    [DllImport("user32")] static extern bool SetProcessDPIAware();
    [DllImport("user32")] static extern bool MoveWindow(IntPtr window, int x, int y, int width, int height, bool repaint);
    [DllImport("user32")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32")] static extern void mouse_event(uint flags, int x, int y, uint data, UIntPtr extra);

    /// <summary>Drags to the middle of the window. Returns what the other program did with it: 0 is nothing, 1 is a copy.</summary>
    public static int Drag(IntPtr target, string[] names, string[] files, bool stream)
    {
        return Drag(target, new MailData(names, files, stream));
    }

    public static int DragFile(IntPtr target, string file)
    {
        var data = new DataObject();
        data.SetFileDropList(new StringCollection { file });
        return Drag(target, data);
    }

    static int Drag(IntPtr target, object data)
    {
        SetProcessDPIAware();
        MoveWindow(target, 0, 130, 1000, 600, true);
        var result = -1;
        using (var form = new Form { Width = 300, Height = 120, TopMost = true, StartPosition = FormStartPosition.Manual, Location = new Point(20, 0), Text = "Mail" })
        {
            form.MouseDown += (s, e) => { result = (int)form.DoDragDrop(data, DragDropEffects.Copy | DragDropEffects.Move); };
            form.Show();
            var done = false;
            var hand = new Thread(() =>
            {
                Thread.Sleep(500);
                SetCursorPos(150, 80);
                Thread.Sleep(200);
                mouse_event(2, 0, 0, 0, UIntPtr.Zero);
                for (var i = 1; i <= 20; i++)
                {
                    Thread.Sleep(30);
                    SetCursorPos(150 + i * 17, 80 + i * 18);
                    mouse_event(1, 1, 0, 0, UIntPtr.Zero);
                }
                Thread.Sleep(300);
                mouse_event(4, 0, 0, 0, UIntPtr.Zero);
                Thread.Sleep(500);
                done = true;
            });
            hand.Start();
            while (!done) { Application.DoEvents(); Thread.Sleep(5); }
        }
        return result;
    }

    sealed class MailData : System.Runtime.InteropServices.ComTypes.IDataObject
    {
        const int WrongFormat = unchecked((int)0x80040064), WrongIndex = unchecked((int)0x80040068), NotImplemented = unchecked((int)0x80004001);
        static readonly short descriptors = (short)DataFormats.GetFormat("FileGroupDescriptorW").Id, contents = (short)DataFormats.GetFormat("FileContents").Id;
        readonly string[] names, files;
        readonly bool stream;

        public MailData(string[] names, string[] files, bool stream) { this.names = names; this.files = files; this.stream = stream; }

        [DllImport("kernel32")] static extern IntPtr GlobalAlloc(uint flags, UIntPtr size);
        [DllImport("kernel32")] static extern IntPtr GlobalLock(IntPtr handle);
        [DllImport("kernel32")] static extern bool GlobalUnlock(IntPtr handle);
        [DllImport("ole32")] static extern int CreateStreamOnHGlobal(IntPtr handle, bool release, out IStream stream);
        [DllImport("shell32")] static extern int SHCreateStdEnumFmtEtc(uint count, [In] FORMATETC[] formats, out IEnumFORMATETC result);

        static IntPtr Memory(byte[] bytes)
        {
            var handle = GlobalAlloc(2, (UIntPtr)(uint)bytes.Length);
            Marshal.Copy(bytes, 0, GlobalLock(handle), bytes.Length);
            GlobalUnlock(handle);
            return handle;
        }

        byte[] Descriptors()
        {
            const int size = 592;
            var bytes = new byte[4 + names.Length * size];
            BitConverter.GetBytes(names.Length).CopyTo(bytes, 0);
            for (var i = 0; i < names.Length; i++)
            {
                var at = 4 + i * size;
                if (!stream)
                {
                    BitConverter.GetBytes(0x40).CopyTo(bytes, at);
                    BitConverter.GetBytes((int)new FileInfo(files[i]).Length).CopyTo(bytes, at + 68);
                }
                Encoding.Unicode.GetBytes(names[i]).CopyTo(bytes, at + 72);
            }
            return bytes;
        }

        public void GetData(ref FORMATETC format, out STGMEDIUM medium)
        {
            medium = new STGMEDIUM();
            if (format.cfFormat == descriptors && (format.tymed & TYMED.TYMED_HGLOBAL) != 0)
            {
                medium.tymed = TYMED.TYMED_HGLOBAL;
                medium.unionmember = Memory(Descriptors());
            }
            else if (format.cfFormat == contents)
            {
                if (format.lindex < 0 || format.lindex >= files.Length) Marshal.ThrowExceptionForHR(WrongIndex);
                var memory = Memory(File.ReadAllBytes(files[format.lindex]));
                if (stream)
                {
                    IStream result;
                    Marshal.ThrowExceptionForHR(CreateStreamOnHGlobal(memory, true, out result));
                    // Left at the end, as some programs do after writing it.
                    result.Seek(0, 2, IntPtr.Zero);
                    medium.tymed = TYMED.TYMED_ISTREAM;
                    medium.unionmember = Marshal.GetComInterfaceForObject(result, typeof(IStream));
                }
                else
                {
                    medium.tymed = TYMED.TYMED_HGLOBAL;
                    medium.unionmember = memory;
                }
            }
            else Marshal.ThrowExceptionForHR(WrongFormat);
        }

        public int QueryGetData(ref FORMATETC format) { return format.cfFormat == descriptors || format.cfFormat == contents ? 0 : WrongFormat; }

        public IEnumFORMATETC EnumFormatEtc(DATADIR direction)
        {
            var formats = new[]
            {
                new FORMATETC { cfFormat = descriptors, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = TYMED.TYMED_HGLOBAL },
                new FORMATETC { cfFormat = contents, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = TYMED.TYMED_ISTREAM },
            };
            IEnumFORMATETC result;
            Marshal.ThrowExceptionForHR(SHCreateStdEnumFmtEtc(2, formats, out result));
            return result;
        }

        public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium) { Marshal.ThrowExceptionForHR(NotImplemented); }
        public int GetCanonicalFormatEtc(ref FORMATETC format, out FORMATETC result) { result = format; return NotImplemented; }
        public void SetData(ref FORMATETC format, ref STGMEDIUM medium, bool release) { Marshal.ThrowExceptionForHR(NotImplemented); }
        public int DAdvise(ref FORMATETC format, ADVF flags, IAdviseSink sink, out int connection) { connection = 0; return NotImplemented; }
        public void DUnadvise(int connection) { }
        public int EnumDAdvise(out IEnumSTATDATA result) { result = null; return NotImplemented; }
    }
}
