using System.Runtime.InteropServices;

/// <summary>
/// Native folder picker (IFileOpenDialog with FOS_PICKFOLDERS).
/// Avoids WinForms/WPF so the trimmed single-file build stays small.
/// </summary>
internal static class FolderPicker {
	public static string? Pick(IntPtr owner, string title) {
		var dialog = (IFileOpenDialog)new FileOpenDialogCoClass();
		try {
			dialog.GetOptions(out uint options);
			dialog.SetOptions(options | FosPickFolders | FosForceFileSystem | FosPathMustExist | FosNoChangeDir);
			dialog.SetTitle(title);
			int hr = dialog.Show(owner);
			if (hr != 0) return null; // canceled or failed

			dialog.GetResult(out IShellItem item);
			try {
				item.GetDisplayName(SigdnFilePath, out IntPtr psz);
				try { return Marshal.PtrToStringUni(psz); }
				finally { Marshal.FreeCoTaskMem(psz); }
			} finally {
				Marshal.ReleaseComObject(item);
			}
		} catch {
			return null;
		} finally {
			Marshal.ReleaseComObject(dialog);
		}
	}

	const uint FosNoChangeDir = 0x8;
	const uint FosPickFolders = 0x20;
	const uint FosForceFileSystem = 0x40;
	const uint FosPathMustExist = 0x800;
	const uint SigdnFilePath = 0x80058000;

	[ComImport, Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")]
	class FileOpenDialogCoClass { }

	[ComImport, Guid("b4db1657-70d7-485e-8e3e-6fcb5a5c1802"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	interface IModalWindow {
		[PreserveSig] int Show(IntPtr parent);
	}

	[ComImport, Guid("42f85136-db7e-439c-85f1-e4075d135fc8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	interface IFileDialog : IModalWindow {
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
	}

	[ComImport, Guid("d57c7288-d4ad-4768-be02-9d969532d960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	interface IFileOpenDialog : IFileDialog {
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