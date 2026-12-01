using System.Text;
using Nomad.Core.Files;
using Xunit;

namespace Nomad.Core.Tests;

public sealed class FilePreviewTests
{
    [Theory]
    [InlineData("notes.md", FilePreviewKind.Markdown)]
    [InlineData("README.MARKDOWN", FilePreviewKind.Markdown)]
    [InlineData("shot.png", FilePreviewKind.Image)]
    [InlineData("photo.JPG", FilePreviewKind.Image)]
    [InlineData("anim.webp", FilePreviewKind.Image)]
    [InlineData("log.txt", FilePreviewKind.Text)]
    [InlineData("config.json", FilePreviewKind.Text)]
    [InlineData("Program.cs", FilePreviewKind.Text)]
    [InlineData("README", FilePreviewKind.Text)]
    [InlineData("Dockerfile", FilePreviewKind.Text)]
    [InlineData("report.pdf", FilePreviewKind.None)]
    [InlineData("archive.zip", FilePreviewKind.None)]
    [InlineData("app.apk", FilePreviewKind.None)]
    [InlineData("", FilePreviewKind.None)]
    [InlineData(null, FilePreviewKind.None)]
    public void KindOf_classifies_files(string? name, FilePreviewKind expected)
    {
        Assert.Equal(expected, FilePreview.KindOf(name));
    }

    [Fact]
    public void TryDecodeText_decodes_utf8_and_strips_bom()
    {
        var payload = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("# Hello\nWorld")).ToArray();

        Assert.True(FilePreview.TryDecodeText(payload, out var text));
        Assert.Equal("# Hello\nWorld", text);
    }

    [Fact]
    public void TryDecodeText_decodes_utf16_le_with_bom()
    {
        var payload = new byte[] { 0xFF, 0xFE }.Concat(Encoding.Unicode.GetBytes("PowerShell log line")).ToArray();

        Assert.True(FilePreview.TryDecodeText(payload, out var text));
        Assert.Equal("PowerShell log line", text);
    }

    [Fact]
    public void TryDecodeText_rejects_nul_bytes()
    {
        var payload = new byte[] { (byte)'a', 0, (byte)'b' };

        Assert.False(FilePreview.TryDecodeText(payload, out _));
    }

    [Fact]
    public void TryDecodeText_rejects_oversized_payload()
    {
        var payload = new byte[FilePreview.MaxTextBytes + 1];
        Array.Fill(payload, (byte)'x');

        Assert.False(FilePreview.TryDecodeText(payload, out _));
    }

    [Fact]
    public void TryReadTextFile_reads_valid_file_and_rejects_missing_or_binary()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nomad-filepreview-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var mdPath = Path.Combine(dir, "doc.md");
            File.WriteAllText(mdPath, "# Title\n\nBody text.", Encoding.UTF8);

            Assert.True(FilePreview.TryReadTextFile(mdPath, out var text, out var error));
            Assert.Null(error);
            Assert.Equal("# Title\n\nBody text.", text);

            var binPath = Path.Combine(dir, "fake.txt");
            File.WriteAllBytes(binPath, new byte[] { 0x41, 0x00, 0x42 });
            Assert.False(FilePreview.TryReadTextFile(binPath, out _, out var binError));
            Assert.NotNull(binError);

            Assert.False(FilePreview.TryReadTextFile(Path.Combine(dir, "missing.md"), out _, out var missingError));
            Assert.NotNull(missingError);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
