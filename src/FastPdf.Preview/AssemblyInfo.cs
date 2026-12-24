using System.Runtime.InteropServices;

// This library runs inside a Windows process. It only calls libraries that belong to Windows; Exports loads PDFium.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
