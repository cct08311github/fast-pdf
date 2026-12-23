using System.Runtime.InteropServices;

// Never look for native libraries in the current folder, which can be the shared folder a PDF was opened from.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
