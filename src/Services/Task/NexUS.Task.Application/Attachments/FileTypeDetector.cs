using System.IO.Compression;

namespace NexUS.Tasks.Application.Attachments;

/// <summary>Tipe file yang diizinkan sebagai lampiran (NX-036).</summary>
public sealed record AllowedFileType(string Name, string ContentType, IReadOnlyList<string> Extensions);

/// <summary>
/// Menentukan tipe file dari isinya (magic bytes), bukan dari ekstensi atau Content-Type kiriman klien (CONTEXT.md bagian
/// 8). docx/xlsx adalah arsip ZIP OOXML, sehingga isi arsipnya ikut diperiksa.
/// </summary>
public static class FileTypeDetector
{
    public static readonly AllowedFileType Pdf = new("pdf", "application/pdf", [".pdf"]);
    public static readonly AllowedFileType Png = new("png", "image/png", [".png"]);
    public static readonly AllowedFileType Jpeg = new("jpg", "image/jpeg", [".jpg", ".jpeg"]);
    public static readonly AllowedFileType Docx = new("docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document", [".docx"]);
    public static readonly AllowedFileType Xlsx = new("xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", [".xlsx"]);

    public static IReadOnlyList<AllowedFileType> All { get; } = [Pdf, Png, Jpeg, Docx, Xlsx];

    public static string AllowedNames => string.Join(", ", All.Select(t => t.Name));

    private static readonly byte[] PdfMagic = "%PDF-"u8.ToArray();
    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] JpegMagic = [0xFF, 0xD8, 0xFF];
    private static readonly byte[] ZipMagic = [0x50, 0x4B, 0x03, 0x04];

    /// <summary>
    /// Tipe file menurut isi <paramref name="content"/> (stream harus bisa di-seek; posisi dikembalikan ke awal), atau null
    /// bila bukan tipe yang diizinkan.
    /// </summary>
    public static AllowedFileType? Detect(Stream content)
    {
        content.Position = 0;
        Span<byte> header = stackalloc byte[8];
        var read = content.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        content.Position = 0;
        header = header[..read];

        if (header.StartsWith(PdfMagic)) return Pdf;
        if (header.StartsWith(PngMagic)) return Png;
        if (header.StartsWith(JpegMagic)) return Jpeg;
        if (header.StartsWith(ZipMagic)) return DetectOfficeDocument(content);
        return null;
    }

    /// <summary>Tipe hanya diterima bila ekstensi nama file cocok dengan isinya (mis. .pdf berisi .exe ditolak).</summary>
    public static bool ExtensionMatches(AllowedFileType type, string fileName) =>
        type.Extensions.Contains(Path.GetExtension(fileName), StringComparer.OrdinalIgnoreCase);

    private static AllowedFileType? DetectOfficeDocument(Stream content)
    {
        try
        {
            using var zip = new ZipArchive(content, ZipArchiveMode.Read, leaveOpen: true);
            if (zip.GetEntry("[Content_Types].xml") is null) return null;
            if (zip.GetEntry("word/document.xml") is not null) return Docx;
            if (zip.GetEntry("xl/workbook.xml") is not null) return Xlsx;
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            // Arsip rusak/buatan (offset central directory palsu, dsb.) bisa memicu berbagai exception: tetap bukan dokumen sah.
            return null;
        }
        finally
        {
            content.Position = 0;
        }
    }
}
