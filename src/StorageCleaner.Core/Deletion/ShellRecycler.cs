using System.Runtime.InteropServices;

namespace StorageCleaner.Core.Deletion;

internal readonly record struct RecycleResult(bool Recycled, int HResult, bool RefusedPermanentDelete);

/// <summary>
/// Moves one item to the Recycle Bin with the Windows shell's IFileOperation, without any shell UI.
/// Safety: if Windows reports that the item cannot go to the Recycle Bin (too large, unsupported drive, …) the shell
/// would normally delete it permanently. The progress sink vetoes that, so "Recycle Bin" can never silently become a
/// permanent delete. Must be called on an STA thread.
/// </summary>
internal static class ShellRecycler
{
    private const uint FOF_SILENT = 0x4, FOF_NOCONFIRMATION = 0x10, FOF_ALLOWUNDO = 0x40, FOF_NOCONFIRMMKDIR = 0x200, FOF_NOERRORUI = 0x400;
    private const uint FOFX_RECYCLEONDELETE = 0x00080000, FOFX_EARLYFAILURE = 0x00100000;
    private const uint TSF_DELETE_RECYCLE_IF_POSSIBLE = 0x80;
    private const int E_ABORT = unchecked((int)0x80004004);
    public const int COPYENGINE_E_RECYCLE_BIN_NOT_FOUND = unchecked((int)0x80270089);

    private static readonly Guid ClsidFileOperation = new("3ad05575-8857-4850-9277-11b85bdb8e09");
    private static readonly Guid IidShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");

    public static RecycleResult Recycle(string normalizedPath)
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("ShellRecycler must run on an STA thread.");

        int hr = SHCreateItemFromParsingName(normalizedPath, 0, IidShellItem, out var item);
        if (hr < 0 || item is null) return new RecycleResult(false, hr, false);

        var op = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(ClsidFileOperation, throwOnError: true)!)!;
        var sink = new Sink();
        try
        {
            op.SetOperationFlags(FOF_SILENT | FOF_NOCONFIRMATION | FOF_NOCONFIRMMKDIR | FOF_NOERRORUI | FOF_ALLOWUNDO
                                 | FOFX_RECYCLEONDELETE | FOFX_EARLYFAILURE);
            op.DeleteItem(item, sink);
            try { op.PerformOperations(); }
            catch (COMException ex) { sink.FirstError ??= ex.HResult; }

            int final = sink.PostDeleteHr ?? sink.FirstError ?? 0;
            bool recycled = !sink.RefusedPermanent && final >= 0 && sink.PostDeleteHr is not null;
            return new RecycleResult(recycled, sink.RefusedPermanent ? COPYENGINE_E_RECYCLE_BIN_NOT_FOUND : final, sink.RefusedPermanent);
        }
        finally
        {
            Marshal.ReleaseComObject(op);
            Marshal.ReleaseComObject(item);
        }
    }

    [ComVisible(true)]
    private sealed class Sink : IFileOperationProgressSink
    {
        public bool RefusedPermanent;
        public int? PostDeleteHr;
        public int? FirstError;

        public int PreDeleteItem(uint flags, IShellItem item)
        {
            if ((flags & TSF_DELETE_RECYCLE_IF_POSSIBLE) == 0)
            {
                // The shell is about to delete permanently instead of recycling: refuse.
                RefusedPermanent = true;
                return E_ABORT;
            }
            return 0;
        }

        public int PostDeleteItem(uint flags, IShellItem item, int hrDelete, IShellItem? newlyCreated)
        {
            PostDeleteHr ??= hrDelete;
            if (hrDelete < 0) FirstError ??= hrDelete;
            return 0;
        }

        public int FinishOperations(int hrResult)
        {
            if (hrResult < 0) FirstError ??= hrResult;
            return 0;
        }

        public int StartOperations() => 0;
        public int PreRenameItem(uint f, IShellItem i, string? n) => 0;
        public int PostRenameItem(uint f, IShellItem i, string? n, int hr, IShellItem? c) => 0;
        public int PreMoveItem(uint f, IShellItem i, IShellItem d, string? n) => 0;
        public int PostMoveItem(uint f, IShellItem i, IShellItem d, string? n, int hr, IShellItem? c) => 0;
        public int PreCopyItem(uint f, IShellItem i, IShellItem d, string? n) => 0;
        public int PostCopyItem(uint f, IShellItem i, IShellItem d, string? n, int hr, IShellItem? c) => 0;
        public int PreNewItem(uint f, IShellItem d, string? n) => 0;
        public int PostNewItem(uint f, IShellItem d, string? n, string? t, uint a, int hr, IShellItem? i) => 0;
        public int UpdateProgress(uint total, uint soFar) => 0;
        public int ResetTimer() => 0;
        public int PauseTimer() => 0;
        public int ResumeTimer() => 0;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(string path, nint bindCtx, in Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem? item);
}

[ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IShellItem
{
    void BindToHandler(nint pbc, in Guid bhid, in Guid riid, out nint ppv);
    void GetParent(out IShellItem parent);
    void GetDisplayName(uint sigdn, out nint name);
    void GetAttributes(uint mask, out uint attributes);
    void Compare(IShellItem other, uint hint, out int order);
}

[ComImport, Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IFileOperation
{
    uint Advise(IFileOperationProgressSink sink);
    void Unadvise(uint cookie);
    void SetOperationFlags(uint flags);
    void SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
    void SetProgressDialog([MarshalAs(UnmanagedType.IUnknown)] object dialog);
    void SetProperties([MarshalAs(UnmanagedType.IUnknown)] object properties);
    void SetOwnerWindow(nint hwnd);
    void ApplyPropertiesToItem(IShellItem item);
    void ApplyPropertiesToItems([MarshalAs(UnmanagedType.IUnknown)] object items);
    void RenameItem(IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string newName, IFileOperationProgressSink? sink);
    void RenameItems([MarshalAs(UnmanagedType.IUnknown)] object items, [MarshalAs(UnmanagedType.LPWStr)] string newName);
    void MoveItem(IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? newName, IFileOperationProgressSink? sink);
    void MoveItems([MarshalAs(UnmanagedType.IUnknown)] object items, IShellItem destination);
    void CopyItem(IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? newName, IFileOperationProgressSink? sink);
    void CopyItems([MarshalAs(UnmanagedType.IUnknown)] object items, IShellItem destination);
    void DeleteItem(IShellItem item, IFileOperationProgressSink? sink);
    void DeleteItems([MarshalAs(UnmanagedType.IUnknown)] object items);
    void NewItem(IShellItem destination, uint attributes, [MarshalAs(UnmanagedType.LPWStr)] string name,
        [MarshalAs(UnmanagedType.LPWStr)] string? template, IFileOperationProgressSink? sink);
    void PerformOperations();
    [return: MarshalAs(UnmanagedType.Bool)] bool GetAnyOperationsAborted();
}

[ComImport, Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IFileOperationProgressSink
{
    [PreserveSig] int StartOperations();
    [PreserveSig] int FinishOperations(int hrResult);
    [PreserveSig] int PreRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string? newName);
    [PreserveSig] int PostRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string? newName, int hrRename, IShellItem? newlyCreated);
    [PreserveSig] int PreMoveItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? newName);
    [PreserveSig] int PostMoveItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? newName, int hrMove, IShellItem? newlyCreated);
    [PreserveSig] int PreCopyItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? newName);
    [PreserveSig] int PostCopyItem(uint flags, IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? newName, int hrCopy, IShellItem? newlyCreated);
    [PreserveSig] int PreDeleteItem(uint flags, IShellItem item);
    [PreserveSig] int PostDeleteItem(uint flags, IShellItem item, int hrDelete, IShellItem? newlyCreated);
    [PreserveSig] int PreNewItem(uint flags, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? newName);
    [PreserveSig] int PostNewItem(uint flags, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? newName,
        [MarshalAs(UnmanagedType.LPWStr)] string? templateName, uint attributes, int hrNew, IShellItem? newItem);
    [PreserveSig] int UpdateProgress(uint workTotal, uint workSoFar);
    [PreserveSig] int ResetTimer();
    [PreserveSig] int PauseTimer();
    [PreserveSig] int ResumeTimer();
}
