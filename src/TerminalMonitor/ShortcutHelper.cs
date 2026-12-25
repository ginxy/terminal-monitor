using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace TerminalMonitor;

public static class ShortcutHelper
{
    public const string AppUserModelId = "Ginxy.TerminalMonitor.1";
    public const string ShortcutDisplayName = "Global Terminal Monitor.lnk";

    private static readonly Guid CLSID_ShellLink = new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid FMTID_AppUserModel = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
    private const uint PID_AppUserModel_ID = 5;
    private const ushort VT_LPWSTR = 31;

    public static void InstallShortcuts(string targetExe, bool includeDesktop)
    {
        if (string.IsNullOrWhiteSpace(targetExe) || !File.Exists(targetExe))
            return;

        string workingDir = Path.GetDirectoryName(targetExe) ?? Environment.CurrentDirectory;
        string description = "Persistent Windows terminal sessions with right-click Jump List launchers";

        string startMenuDir = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        if (!string.IsNullOrWhiteSpace(startMenuDir))
        {
            Directory.CreateDirectory(startMenuDir);
            CreateShortcutWithAppId(
                Path.Combine(startMenuDir, ShortcutDisplayName),
                targetExe,
                workingDir,
                description);
        }

        if (includeDesktop)
        {
            string desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (!string.IsNullOrWhiteSpace(desktopDir))
            {
                CreateShortcutWithAppId(
                    Path.Combine(desktopDir, ShortcutDisplayName),
                    targetExe,
                    workingDir,
                    description);
            }
        }
    }

    public static void CreateShortcutWithAppId(
        string shortcutPath,
        string targetExe,
        string workingDir,
        string description)
    {
        var linkType = Type.GetTypeFromCLSID(CLSID_ShellLink)
            ?? throw new InvalidOperationException("Failed to resolve ShellLink COM class.");
        object rawObj = Activator.CreateInstance(linkType)
            ?? throw new InvalidOperationException("Failed to instantiate ShellLink COM object.");

        try
        {
            var shellLink = (IShellLinkW)rawObj;
            shellLink.SetPath(targetExe);
            shellLink.SetWorkingDirectory(workingDir);
            shellLink.SetDescription(description);
            shellLink.SetIconLocation(targetExe, 0);

            var propStore = (IPropertyStore)rawObj;
            var pkey = new PROPERTYKEY { fmtid = FMTID_AppUserModel, pid = PID_AppUserModel_ID };
            var pv = new PROPVARIANT
            {
                vt = VT_LPWSTR,
                pwszVal = Marshal.StringToCoTaskMemUni(AppUserModelId)
            };
            try
            {
                propStore.SetValue(ref pkey, ref pv);
                propStore.Commit();
            }
            finally
            {
                PropVariantClear(ref pv);
            }

            var persistFile = (IPersistFile)rawObj;
            persistFile.Save(shortcutPath, true);
        }
        finally
        {
            Marshal.FinalReleaseComObject(rawObj);
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public IntPtr pwszVal;
        public IntPtr padding;
    }

    [ComImport]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out uint cProps);
        void GetAt(uint iProp, out PROPERTYKEY pkey);
        void GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
        void SetValue(ref PROPERTYKEY key, ref PROPVARIANT propvar);
        void Commit();
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT pvar);
}
