using System.Runtime.InteropServices;

internal static class FolderPicker {
    public static string? Pick(IntPtr owner, string title) {
        IFileOpenDialog? dialog = null;
        string step = "activate";
        try {
            dialog = (IFileOpenDialog)new FileOpenDialogCoClass();

            step = "GetOptions"; dialog.GetOptions(out uint options);
            step = "SetOptions"; dialog.SetOptions(options | FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST | FOS_NOCHANGEDIR);
            step = "SetTitle";   dialog.SetTitle(title);

            step = "Show";
            int hr = dialog.Show(owner);
            if (hr == unchecked((int)0x800704C7)) return null; // user cancel
            if (hr != 0) throw new COMException("Show hr=0x" + hr.ToString("X8"), hr);

            step = "GetResult"; dialog.GetResult(out IShellItem item);
            step = "GetDisplayName";
            try {
                item.GetDisplayName(SIGDN_FILESYSPATH, out IntPtr psz);
                try { return Marshal.PtrToStringUni(psz); }
                finally { Marshal.FreeCoTaskMem(psz); }
            } finally { Marshal.ReleaseComObject(item); }
        } catch (Exception ex) {
            Native.ShowMessage(owner, step + " -> " + ex, "FolderPicker error");
            return null;
        } finally {
            if (dialog != null) Marshal.ReleaseComObject(dialog);
        }
    }

    const uint FOS_NOCHANGEDIR   = 0x8;
    const uint FOS_PICKFOLDERS   = 0x20;
    const uint FOS_FORCEFILESYSTEM = 0x40;
    const uint FOS_PATHMUSTEXIST = 0x800;
    const uint SIGDN_FILESYSPATH = 0x80058000;

    [ComImport, Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")]
    class FileOpenDialogCoClass { }

    // Satu interface datar: urutan vtable PERSIS urutan COM untuk IFileOpenDialog
    // (IModalWindow.Show dulu, lalu seluruh IFileDialog, lalu IFileOpenDialog).
    [ComImport, Guid("d57c7288-d4ad-4768-be02-9d969532d960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFileOpenDialog {
        [PreserveSig] int Show(IntPtr parent);
        void SetFileTypes(uint cFileTypes, IntPtr rgFilterSpec);
        void SetFileTypeIndex(uint iFileType);
        void GetFileTypeIndex(out uint piFileType);
        void Advise(IntPtr pfde, out uint pdwCookie);
        void Unadvise(uint dwCookie);
        void SetOptions(uint fos);
        void GetOptions(out uint pfos);
        void SetDefaultFolder(IShellItem psi);
        void SetFolder(IShellItem psi);
        void GetFolder(out IShellItem ppsi);
        void GetCurrentSelection(out IShellItem ppsi);
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
        void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
        void GetResult(out IShellItem ppsi);
        void AddPlace(IShellItem psi, uint fdap);
        void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
        void Close(int hr);
        void SetClientGuid(ref Guid guid);
        void ClearClientData();
        void SetFilter(IntPtr pFilter);
        void GetResults(out IntPtr ppenum);
        void GetSelectedItems(out IntPtr ppsai);
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem {
        void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        void GetParent(out IShellItem ppsi);
        void GetDisplayName(uint sigdnName, out IntPtr ppszName);
        void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        void Compare(IShellItem psi, uint hint, out int piOrder);
    }
}