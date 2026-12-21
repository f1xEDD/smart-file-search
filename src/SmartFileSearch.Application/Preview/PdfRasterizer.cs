using System.Runtime.InteropServices;
using System.IO.MemoryMappedFiles;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace SmartFileSearch.Application.Preview;

internal interface IPdfRasterizer : IDisposable
{
    int PageCount { get; }
    Page ReadPage(int page, CancellationToken cancellationToken);
    byte[] Render(int page, int width, int height, CancellationToken cancellationToken);
}

// PDFium is process-global and not thread safe. No native handle escapes this lock.
internal sealed partial class PdfRasterizer : IPdfRasterizer
{
    private static readonly Lock Gate = new();
    private static bool _initialized;

    private readonly MemoryMappedViewStream _view;
    private readonly PdfDocument _reader;
    private readonly Lock _readerGate = new();
    private readonly NativeDocument _native;
    public int PageCount => _reader.NumberOfPages;

    public PdfRasterizer(FileStream file, string dataDirectory, CancellationToken cancellationToken)
    {
        // Never map mutable source pages. Keep large snapshots in a private file
        // so the operating system can evict pages without reserving the whole PDF in RAM.
        long size = file.Length;
        using var backing = size > 32L * 1024 * 1024 ? PreviewScratch.Create(dataDirectory) : null;
        using var map = backing is null ? MemoryMappedFile.CreateNew(null, size) :
            MemoryMappedFile.CreateFromFile(backing, null, size, MemoryMappedFileAccess.ReadWrite,
                HandleInheritability.None, leaveOpen: true);
        using (var snapshot = map.CreateViewStream(0, size))
        {
            file.Position = 0;
            byte[] buffer = new byte[65536];
            while (snapshot.Position < snapshot.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int length = (int)Math.Min(snapshot.Length - snapshot.Position, buffer.Length);
                file.ReadExactly(buffer.AsSpan(0, length));
                snapshot.Write(buffer, 0, length);
            }
        }
        _view = map.CreateViewStream(0, size, MemoryMappedFileAccess.Read);
        try
        {
            _reader = PdfDocument.Open(_view, new ParsingOptions { MaxStackDepth = 128 });
            try { _native = new NativeDocument(_view); }
            catch { _reader.Dispose(); throw; }
        }
        catch { _view.Dispose(); throw; }
    }

    public Page ReadPage(int page, CancellationToken cancellationToken)
    {
        lock (_readerGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return _reader.GetPage(page);
        }
    }

    public void Dispose()
    {
        _native.Dispose();
        lock (_readerGate)
        {
            _reader.Dispose();
            _view.Dispose();
        }
    }

    // PDFium borrows the mapped bytes for the full lifetime of the native document.
    private sealed class NativeDocument : SafeHandle
    {
        private readonly Microsoft.Win32.SafeHandles.SafeMemoryMappedViewHandle _memory;
        public override bool IsInvalid => handle == 0;
        public NativeDocument(MemoryMappedViewStream view) : base(0, true)
        {
            _memory = view.SafeMemoryMappedViewHandle;
            bool retained = false;
            try
            {
                _memory.DangerousAddRef(ref retained);
                lock (Gate)
                {
                    if (!_initialized)
                    {
                        FPDF_InitLibrary();
                        _initialized = true;
                    }
                    SetHandle(Check(FPDF_LoadMemDocument64(_memory.DangerousGetHandle(), checked((nuint)view.Length), 0)));
                }
            }
            catch
            {
                if (retained) _memory.DangerousRelease();
                throw;
            }
        }

        protected override bool ReleaseHandle()
        {
            lock (Gate) FPDF_CloseDocument(handle);
            _memory.DangerousRelease();
            return true;
        }
    }

    public unsafe byte[] Render(int page, int width, int height, CancellationToken cancellationToken)
    {
        lock (Gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_native.IsClosed, this);
            nint handle = Check(FPDF_LoadPage(_native.DangerousGetHandle(), page - 1));
            try
            {
                byte[] pixels = new byte[checked(width * height * 4)];
                Array.Fill(pixels, byte.MaxValue);
                fixed (byte* buffer = pixels)
                {
                    nint bitmap = Check(FPDFBitmap_CreateEx(width, height, 4, (nint)buffer, width * 4));
                    try { FPDF_RenderPageBitmap(bitmap, handle, 0, 0, width, height, 0, 1); }
                    finally { FPDFBitmap_Destroy(bitmap); }
                }
                cancellationToken.ThrowIfCancellationRequested();
                return pixels;
            }
            finally { FPDF_ClosePage(handle); }
        }
    }

    private static nint Check(nint pointer) => pointer != 0 ? pointer : throw new InvalidDataException();

    [LibraryImport("pdfium")] private static partial void FPDF_InitLibrary();
    [LibraryImport("pdfium")] private static partial nint FPDF_LoadMemDocument64(nint data, nuint length, nint password);
    [LibraryImport("pdfium")] private static partial nint FPDF_LoadPage(nint document, int index);
    [LibraryImport("pdfium")] private static partial nint FPDFBitmap_CreateEx(int width, int height, int format, nint buffer, int stride);
    [LibraryImport("pdfium")] private static partial void FPDF_RenderPageBitmap(nint bitmap, nint page, int x, int y,
        int width, int height, int rotation, int flags);
    [LibraryImport("pdfium")] private static partial void FPDFBitmap_Destroy(nint bitmap);
    [LibraryImport("pdfium")] private static partial void FPDF_ClosePage(nint page);
    [LibraryImport("pdfium")] private static partial void FPDF_CloseDocument(nint document);
}
