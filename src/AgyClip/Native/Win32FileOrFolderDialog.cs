using System.IO;
using System.Runtime.InteropServices;

namespace AgyClip.Native;

/// <summary>
/// Native Windows Explorer IFileOpenDialog supporting picking files, folders, or mixed items
/// using only the standard two buttons ([Send] and [Cancel]):
/// - Selecting only files submits natively via IFileOpenDialog.GetResults().
/// - Selecting any folder (or mixed files + folders) and clicking [Send] returns all selected items
///   directly instead of navigating into the folder.
/// - With nothing selected (and empty filename box), clicking [Send] returns the current folder.
/// Double-clicking a folder still navigates inside naturally.
/// Falls back cleanly to Microsoft.Win32.OpenFileDialog if COM initialization fails.
/// </summary>
public static class Win32FileOrFolderDialog
{
    private const uint FOS_FORCEFILESYSTEM = 0x00000040;
    private const uint FOS_ALLOWMULTISELECT = 0x00000200;
    private const uint FOS_PATHMUSTEXIST = 0x00000800;
    private const uint SIGDN_FILESYSPATH = 0x80058000;
    private const int E_NOTIMPL = unchecked((int)0x80004001);
    private const uint WM_CLOSE = 0x0010;
    private const uint WM_COMMAND = 0x0111;
    private const uint WM_NCDESTROY = 0x0082;
    private const int IDOK = 1;
    private const int BN_CLICKED = 0;
    private static readonly UIntPtr SubclassId = new(5021);

    private delegate IntPtr SubclassProc(
        IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(
        IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool RemoveWindowSubclass(
        IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(
        IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDlgItem(IntPtr hDlg, int nIDDlgItem);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")]
    private class FileOpenDialogRCW { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("00000114-0000-0000-C000-000000000046")]
    private interface IOleWindow
    {
        [PreserveSig] int GetWindow(out IntPtr phwnd);
        [PreserveSig] int ContextSensitiveHelp([MarshalAs(UnmanagedType.Bool)] bool fEnterMode);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(IntPtr pbc, in Guid bhid, in Guid riid, out IntPtr ppv);
        [PreserveSig] int GetParent(out IShellItem ppsi);
        [PreserveSig] int GetDisplayName(uint sigdnName, out IntPtr ppszName);
        [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("b63ea76d-1f85-456f-a19c-48159efa858b")]
    private interface IShellItemArray
    {
        [PreserveSig] int BindToHandler(IntPtr pbc, in Guid bhid, in Guid riid, out IntPtr ppvOut);
        [PreserveSig] int GetPropertyStore(int flags, in Guid riid, out IntPtr ppv);
        [PreserveSig] int GetPropertyDescriptionList(IntPtr keyType, in Guid riid, out IntPtr ppv);
        [PreserveSig] int GetAttributes(int attribFlags, uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int GetCount(out uint pdwNumItems);
        [PreserveSig] int GetItemAt(uint dwIndex, out IShellItem ppsi);
        [PreserveSig] int EnumItems(out IntPtr ppenumShellItems);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("d57c7288-d4ad-4768-be02-9d969532d960")]
    private interface IFileOpenDialog
    {
        [PreserveSig] int Show(IntPtr parent);
        [PreserveSig] int SetFileTypes(uint cFileTypes, IntPtr rgFilterSpec);
        [PreserveSig] int SetFileTypeIndex(uint iFileType);
        [PreserveSig] int GetFileTypeIndex(out uint piFileType);
        [PreserveSig] int Advise(IFileDialogEvents pfde, out uint pdwCookie);
        [PreserveSig] int Unadvise(uint dwCookie);
        [PreserveSig] int SetOptions(uint fos);
        [PreserveSig] int GetOptions(out uint pfos);
        [PreserveSig] int SetDefaultFolder(IShellItem psi);
        [PreserveSig] int SetFolder(IShellItem psi);
        [PreserveSig] int GetFolder(out IShellItem ppsi);
        [PreserveSig] int GetCurrentSelection(out IShellItem ppsi);
        [PreserveSig] int SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        [PreserveSig] int GetFileName(out IntPtr ppszName);
        [PreserveSig] int SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
        [PreserveSig] int SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
        [PreserveSig] int SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
        [PreserveSig] int GetResult(out IShellItem ppsi);
        [PreserveSig] int AddPlace(IShellItem psi, int alignment);
        [PreserveSig] int SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
        [PreserveSig] int Close(int hr);
        [PreserveSig] int SetClientGuid(in Guid guid);
        [PreserveSig] int ClearClientData();
        [PreserveSig] int SetFilter(IntPtr pFilter);
        [PreserveSig] int GetResults(out IShellItemArray ppenum);
        [PreserveSig] int GetSelectedItems(out IShellItemArray ppsai);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("973510db-7d7f-452b-8975-74a85828d354")]
    private interface IFileDialogEvents
    {
        [PreserveSig] int OnFileOk(IntPtr pfd);
        [PreserveSig] int OnFolderChanging(IntPtr pfd, IntPtr psiFolder);
        [PreserveSig] int OnFolderChange(IntPtr pfd);
        [PreserveSig] int OnSelectionChange(IntPtr pfd);
        [PreserveSig] int OnShareViolation(IntPtr pfd, IntPtr psi, out int pResponse);
        [PreserveSig] int OnTypeChange(IntPtr pfd);
        [PreserveSig] int OnOverwrite(IntPtr pfd, IntPtr psi, out int pResponse);
    }

    [ClassInterface(ClassInterfaceType.None)]
    private sealed class DialogEventSink : IFileDialogEvents
    {
        private readonly IFileOpenDialog _dialog;
        private readonly SubclassProc _subclassProc;
        private IntPtr _hDlg;
        private IntPtr _hOk;
        private bool _subclassed;

        public string[]? InterceptedPaths { get; private set; }

        public DialogEventSink(IFileOpenDialog dialog)
        {
            _dialog = dialog;
            _subclassProc = WndProc;
        }

        public int OnFileOk(IntPtr pfd) => 0;
        public int OnFolderChanging(IntPtr pfd, IntPtr psiFolder) => 0;

        public int OnFolderChange(IntPtr pfd)
        {
            if (_hDlg == IntPtr.Zero)
            {
                try
                {
                    if (((IOleWindow)_dialog).GetWindow(out IntPtr hDlg) >= 0 && hDlg != IntPtr.Zero)
                    {
                        _hDlg = hDlg;
                        _hOk = GetDlgItem(hDlg, IDOK);
                        _subclassed = SetWindowSubclass(hDlg, _subclassProc, SubclassId, IntPtr.Zero);
                    }
                }
                catch { }
            }
            return 0;
        }

        public int OnSelectionChange(IntPtr pfd) => 0;
        public int OnShareViolation(IntPtr pfd, IntPtr psi, out int pResponse) { pResponse = 0; return E_NOTIMPL; }
        public int OnTypeChange(IntPtr pfd) => 0;
        public int OnOverwrite(IntPtr pfd, IntPtr psi, out int pResponse) { pResponse = 0; return E_NOTIMPL; }

        public void DetachSubclass()
        {
            if (_subclassed && _hDlg != IntPtr.Zero)
            {
                try { RemoveWindowSubclass(_hDlg, _subclassProc, SubclassId); } catch { }
            }
            _subclassed = false;
            _hDlg = IntPtr.Zero;
            _hOk = IntPtr.Zero;
        }

        private IntPtr WndProc(
            IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, IntPtr dwRefData)
        {
            if (uMsg == WM_NCDESTROY)
            {
                DetachSubclass();
                return DefSubclassProc(hWnd, uMsg, wParam, lParam);
            }

            if (uMsg == WM_COMMAND)
            {
                int ctrlId = unchecked((int)(wParam.ToInt64() & 0xFFFF));
                int code = unchecked((int)((wParam.ToInt64() >> 16) & 0xFFFF));
                IntPtr hOk = _hOk != IntPtr.Zero ? _hOk : GetDlgItem(hWnd, IDOK);
                if (ctrlId == IDOK && code == BN_CLICKED && lParam != IntPtr.Zero && lParam == hOk)
                {
                    string[]? intercepted = TryInterceptSelectionOrCurrentFolder();
                    if (intercepted is { Length: > 0 })
                    {
                        InterceptedPaths = intercepted;
                        PostMessage(hWnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                        return IntPtr.Zero;
                    }
                }
            }

            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        private string[]? TryInterceptSelectionOrCurrentFolder()
        {
            var selectedPaths = new List<string>();
            bool hasDirectory = false;
            IShellItemArray? selected = null;
            try
            {
                if (_dialog.GetSelectedItems(out selected) >= 0 && selected is not null &&
                    selected.GetCount(out uint count) >= 0)
                {
                    for (uint i = 0; i < count; i++)
                    {
                        IShellItem? item = null;
                        try
                        {
                            if (selected.GetItemAt(i, out item) >= 0 && item is not null)
                            {
                                string? path = TryGetShellItemPath(item);
                                if (!string.IsNullOrWhiteSpace(path))
                                {
                                    if (Directory.Exists(path))
                                    {
                                        hasDirectory = true;
                                        selectedPaths.Add(path!);
                                    }
                                    else if (File.Exists(path))
                                    {
                                        selectedPaths.Add(path!);
                                    }
                                }
                            }
                        }
                        finally { ReleaseCom(item); }
                    }
                }
            }
            catch { }
            finally { ReleaseCom(selected); }

            if (selectedPaths.Count > 0)
                return hasDirectory ? selectedPaths.ToArray() : null;

            if (!string.IsNullOrWhiteSpace(TryGetFileNameText(_dialog)))
                return null;

            IShellItem? currentFolder = null;
            try
            {
                if (_dialog.GetFolder(out currentFolder) >= 0 && currentFolder is not null)
                {
                    string? path = TryGetShellItemPath(currentFolder);
                    if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                        return new[] { path! };
                }
            }
            catch { }
            finally { ReleaseCom(currentFolder); }

            return null;
        }
    }

    public static string[] ShowPickFilesOrFolders(
        IntPtr ownerHwnd,
        string title,
        string okButtonLabel)
    {
        IFileOpenDialog? dialog = null;
        IShellItemArray? results = null;
        DialogEventSink? sink = null;
        uint cookie = 0;
        bool advised = false;

        try
        {
            dialog = (IFileOpenDialog)new FileOpenDialogRCW();
            if (dialog.GetOptions(out uint opts) >= 0)
                dialog.SetOptions(opts | FOS_ALLOWMULTISELECT | FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST);

            dialog.SetTitle(title);
            dialog.SetOkButtonLabel(okButtonLabel);

            sink = new DialogEventSink(dialog);
            if (dialog.Advise(sink, out cookie) >= 0)
                advised = true;

            int hr = dialog.Show(ownerHwnd);
            if (sink.InterceptedPaths is { Length: > 0 })
                return sink.InterceptedPaths;

            if (hr == 0 && dialog.GetResults(out results) >= 0 && results is not null)
            {
                var list = new List<string>();
                ExtractPaths(results, list);
                return list.ToArray();
            }

            return Array.Empty<string>();
        }
        catch
        {
            var fallback = new Microsoft.Win32.OpenFileDialog
            {
                Multiselect = true,
                Title = title
            };
            return fallback.ShowDialog() == true ? fallback.FileNames : Array.Empty<string>();
        }
        finally
        {
            sink?.DetachSubclass();
            if (advised && dialog is not null)
            {
                try { dialog.Unadvise(cookie); } catch { }
            }
            ReleaseCom(results);
            ReleaseCom(dialog);
            GC.KeepAlive(sink);
        }
    }

    private static void ExtractPaths(IShellItemArray array, List<string> target)
    {
        if (array.GetCount(out uint count) < 0)
            return;

        for (uint i = 0; i < count; i++)
        {
            IShellItem? item = null;
            try
            {
                if (array.GetItemAt(i, out item) >= 0 && item is not null)
                {
                    string? path = TryGetShellItemPath(item);
                    if (!string.IsNullOrWhiteSpace(path) && (File.Exists(path) || Directory.Exists(path)))
                        target.Add(path!);
                }
            }
            finally
            {
                ReleaseCom(item);
            }
        }
    }

    private static string? TryGetShellItemPath(IShellItem item)
    {
        IntPtr ptr = IntPtr.Zero;
        try
        {
            return item.GetDisplayName(SIGDN_FILESYSPATH, out ptr) >= 0 && ptr != IntPtr.Zero
                ? Marshal.PtrToStringUni(ptr)
                : null;
        }
        finally
        {
            if (ptr != IntPtr.Zero)
                Marshal.FreeCoTaskMem(ptr);
        }
    }

    private static string? TryGetFileNameText(IFileOpenDialog dialog)
    {
        IntPtr ptr = IntPtr.Zero;
        try
        {
            return dialog.GetFileName(out ptr) >= 0 && ptr != IntPtr.Zero
                ? Marshal.PtrToStringUni(ptr)
                : null;
        }
        finally
        {
            if (ptr != IntPtr.Zero)
                Marshal.FreeCoTaskMem(ptr);
        }
    }

    private static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            try { Marshal.ReleaseComObject(obj); } catch { }
        }
    }
}
