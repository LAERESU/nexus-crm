using System.IO.Compression;
using FluentAssertions;
using NexUS.BuildingBlocks.Common.Exceptions;
using NexUS.Tasks.Application.Attachments;
using NexUS.Tasks.Domain.Tasks;

namespace NexUS.Tasks.UnitTests;

public class FileTypeDetectorTests
{
    public static byte[] Pdf() => "%PDF-1.7\n1 0 obj\n"u8.ToArray();
    public static byte[] Png() => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13];
    public static byte[] Jpeg() => [0xFF, 0xD8, 0xFF, 0xE0, 0, 16, (byte)'J', (byte)'F'];
    public static byte[] Exe() => [(byte)'M', (byte)'Z', 0x90, 0, 3, 0, 0, 0, 4, 0];

    public static byte[] Office(params string[] entries)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var entry in entries)
            {
                using var writer = new StreamWriter(zip.CreateEntry(entry).Open());
                writer.Write("<x/>");
            }

        return buffer.ToArray();
    }

    private static AllowedFileType? Detect(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        var type = FileTypeDetector.Detect(stream);
        stream.Position.Should().Be(0, "posisi dikembalikan untuk diunggah");
        return type;
    }

    [Fact]
    public void Tipe_dikenali_dari_isi()
    {
        Detect(Pdf()).Should().Be(FileTypeDetector.Pdf);
        Detect(Png()).Should().Be(FileTypeDetector.Png);
        Detect(Jpeg()).Should().Be(FileTypeDetector.Jpeg);
        Detect(Office("[Content_Types].xml", "word/document.xml")).Should().Be(FileTypeDetector.Docx);
        Detect(Office("[Content_Types].xml", "xl/workbook.xml")).Should().Be(FileTypeDetector.Xlsx);
    }

    [Fact]
    public void Isi_yang_tidak_diizinkan_tidak_dikenali()
    {
        Detect(Exe()).Should().BeNull("executable Windows");
        Detect("<html><script>x</script>"u8.ToArray()).Should().BeNull();
        Detect(Office("payload.exe")).Should().BeNull("ZIP biasa bukan dokumen Office");
        Detect([0x50, 0x4B, 0x03, 0x04, 1, 2, 3]).Should().BeNull("ZIP rusak");
        // Header lokal + EOCD palsu yang menunjuk central directory di luar stream.
        Detect([0x50, 0x4B, 0x03, 0x04, 0, 0, 0, 0, 0x50, 0x4B, 0x05, 0x06, 0, 0, 0, 0, 1, 0, 1, 0, 0xFF, 0xFF, 0, 0, 0xFF, 0xFF, 0xFF, 0x7F, 0, 0])
            .Should().BeNull("EOCD palsu");
        Detect([]).Should().BeNull();
    }

    [Theory]
    [InlineData("laporan.pdf", true)]
    [InlineData("LAPORAN.PDF", true)]
    [InlineData("laporan.exe", false)]
    [InlineData("laporan.pdf.exe", false)]
    [InlineData("laporan", false)]
    public void Ekstensi_harus_cocok_dengan_isi(string fileName, bool matches) =>
        FileTypeDetector.ExtensionMatches(FileTypeDetector.Pdf, fileName).Should().Be(matches);

    [Theory]
    [InlineData("../../etc/passwd.pdf", "passwd.pdf")]
    [InlineData("C:\\Users\\a\\lap\"oran<1>.pdf", "laporan1.pdf")]
    [InlineData("  nama.png  ", "nama.png")]
    public void Nama_file_dibersihkan(string input, string expected) => TaskAttachment.CleanFileName(input).Should().Be(expected);

    [Fact]
    public void Nama_kosong_atau_file_lebih_dari_20_MB_ditolak()
    {
        ((Action)(() => TaskAttachment.CleanFileName("../"))).Should().Throw<DomainException>();
        var task = TaskItem.Create(7, Guid.NewGuid(), null, "T", null, TaskPriority.Low, null, Guid.NewGuid());
        ((Action)(() => TaskAttachment.Add(task, "a.pdf", "k", TaskAttachment.MaxSizeBytes + 1, "application/pdf", Guid.NewGuid(), DateTimeOffset.UtcNow)))
            .Should().Throw<DomainException>();
        TaskAttachment.CleanFileName(new string('a', 300) + ".pdf").Should().HaveLength(TaskAttachment.FileNameMaxLength).And.EndWith(".pdf");
        TaskAttachment.CleanFileName("a." + new string('x', 300)).Length.Should().BeLessThanOrEqualTo(TaskAttachment.FileNameMaxLength);
        var emoji = TaskAttachment.CleanFileName(string.Concat(Enumerable.Repeat("\U0001F600", 200)) + ".png");
        emoji.Should().EndWith(".png");
        char.IsHighSurrogate(emoji[^5]).Should().BeFalse("tidak ada surrogate yatim");
    }
}
