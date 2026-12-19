using System.IO.Compression;
using System.Text;
using DocQa.Api.Infrastructure;

namespace DocQa.Api.Documents;

public sealed record ValidatedUpload(string FileName, string Extension, string ContentType);

public sealed class UploadRejectedException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Checks extension, declared MIME type, size and the actual bytes, so a renamed
/// executable or a macro-enabled document is rejected. This isn't antivirus: turn on
/// Upload:MalwareScan=DefenderForStorage for that.
/// </summary>
public sealed class UploadValidator(UploadOptions options)
{
    private const int MaxZipEntries = 5_000;
    private const long MaxUnzippedBytes = 300L * 1024 * 1024;

    private static readonly Dictionary<string, (string Canonical, string[] Accepted)> Types =
        new(StringComparer.OrdinalIgnoreCase)
        {
            [".pdf"] = ("application/pdf", ["application/pdf"]),
            [".docx"] = ("application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                ["application/vnd.openxmlformats-officedocument.wordprocessingml.document"]),
            [".txt"] = ("text/plain", ["text/plain"]),
            // Browsers disagree on Markdown: some send text/markdown, others nothing useful.
            [".md"] = ("text/markdown", ["text/markdown", "text/x-markdown", "text/plain", "application/octet-stream", ""]),
        };

    public static IReadOnlyCollection<string> AllowedExtensions => Types.Keys;

    public ValidatedUpload Validate(string? rawFileName, string? declaredType, byte[] content)
    {
        var fileName = SafeFileName(rawFileName);
        var extension = Path.GetExtension(fileName).ToLowerInvariant();

        if (!Types.TryGetValue(extension, out var type))
            throw new UploadRejectedException("unsupported_type",
                $"'{extension}' files aren't supported. Allowed: {string.Join(", ", Types.Keys)}.");

        var mime = (declaredType ?? "").Split(';')[0].Trim().ToLowerInvariant();
        if (!type.Accepted.Contains(mime))
            throw new UploadRejectedException("mime_mismatch", $"The content type '{mime}' doesn't match a {extension} file.");

        if (content.Length == 0)
            throw new UploadRejectedException("empty_file", "The file is empty.");
        if (content.LongLength > options.MaxBytes)
            throw new UploadRejectedException("too_large", $"The file is larger than the {options.MaxBytes / (1024 * 1024)} MB limit.");

        CheckContent(extension, content);
        return new ValidatedUpload(fileName, extension, type.Canonical);
    }

    internal static string SafeFileName(string? raw)
    {
        var name = Path.GetFileName((raw ?? "").Replace('\\', '/')).Trim();
        var cleaned = new string(name.Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' or ' ' or '(' or ')' ? c : '_').ToArray());
        cleaned = cleaned.Trim(' ', '.');
        if (cleaned.Length == 0) throw new UploadRejectedException("invalid_name", "The file needs a name.");
        if (cleaned.Length <= 150) return cleaned;
        var ext = Path.GetExtension(cleaned);
        return cleaned[..(150 - ext.Length)] + ext;
    }

    private static void CheckContent(string extension, byte[] content)
    {
        // Standard harmless antivirus test string, so the rejection path can be tested.
        // Split so this source file isn't flagged itself.
        if (content.Length < 1024 && Encoding.ASCII.GetString(content).Contains("EICAR-STANDARD-" + "ANTIVIRUS-TEST-FILE"))
            throw new UploadRejectedException("malware_detected", "The file was identified as malware.");

        switch (extension)
        {
            case ".pdf" when !content.AsSpan(0, Math.Min(1024, content.Length)).StartsWith("%PDF-"u8):
                throw new UploadRejectedException("content_mismatch", "The file isn't a valid PDF.");
            case ".docx":
                CheckDocx(content);
                break;
            case ".txt" or ".md":
                CheckText(content);
                break;
        }
    }

    private static void CheckDocx(byte[] content)
    {
        try
        {
            using var zip = new ZipArchive(new MemoryStream(content, writable: false), ZipArchiveMode.Read);
            if (zip.Entries.Count > MaxZipEntries || zip.Entries.Sum(e => e.Length) > MaxUnzippedBytes)
                throw new UploadRejectedException("suspicious_archive", "The document expands to an unreasonable size.");
            if (zip.GetEntry("word/document.xml") is null)
                throw new UploadRejectedException("content_mismatch", "The file isn't a valid Word document.");
            if (zip.Entries.Any(e => e.FullName.EndsWith("vbaProject.bin", StringComparison.OrdinalIgnoreCase)))
                throw new UploadRejectedException("macros_not_allowed", "Documents with macros aren't allowed.");
        }
        catch (InvalidDataException)
        {
            throw new UploadRejectedException("content_mismatch", "The file isn't a valid Word document.");
        }
    }

    private static void CheckText(byte[] content)
    {
        try
        {
            var text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(content);
            if (text.Contains('\0')) throw new UploadRejectedException("content_mismatch", "The file contains binary data.");
        }
        catch (DecoderFallbackException)
        {
            throw new UploadRejectedException("content_mismatch", "The file must be UTF-8 text.");
        }
    }
}
