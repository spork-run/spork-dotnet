#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Spork
{
    /// <summary>
    /// A file to upload as a multipart part. The bytes are buffered in memory so a call can be
    /// retried safely; Spork uploads are capped at tens of megabytes, so this is cheap.
    /// </summary>
    public sealed class SporkFile
    {
        private static readonly Dictionary<string, string> MimeByExtension = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".webp"] = "image/webp",
            [".gif"] = "image/gif", [".avif"] = "image/avif", [".bmp"] = "image/bmp", [".tif"] = "image/tiff",
            [".tiff"] = "image/tiff", [".heic"] = "image/heic", [".svg"] = "image/svg+xml",
            [".mp3"] = "audio/mpeg", [".wav"] = "audio/wav", [".m4a"] = "audio/mp4", [".aac"] = "audio/aac",
            [".ogg"] = "audio/ogg", [".oga"] = "audio/ogg", [".opus"] = "audio/opus", [".flac"] = "audio/flac",
            [".webm"] = "audio/webm", [".mp4"] = "video/mp4", [".mov"] = "video/quicktime",
        };

        /// <summary>Wrap bytes you already have.</summary>
        /// <param name="data">File contents.</param>
        /// <param name="fileName">File name sent in the multipart part (non-ASCII characters are replaced).</param>
        /// <param name="contentType">MIME type; guessed from the extension when omitted.</param>
        public SporkFile(byte[] data, string fileName, string? contentType = null)
        {
            Data = data ?? throw new ArgumentNullException(nameof(data));
            FileName = string.IsNullOrWhiteSpace(fileName) ? "upload" : fileName;
            ContentType = string.IsNullOrWhiteSpace(contentType) ? GuessContentType(FileName) : contentType!;
        }

        /// <summary>File contents.</summary>
        public byte[] Data { get; }

        /// <summary>File name sent in the multipart part.</summary>
        public string FileName { get; }

        /// <summary>MIME type of the part.</summary>
        public string ContentType { get; }

        /// <summary>Read a stream to the end (from its current position) into a <see cref="SporkFile"/>. The stream is not disposed.</summary>
        public static async Task<SporkFile> FromStreamAsync(Stream stream, string fileName, string? contentType = null, CancellationToken cancellationToken = default)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            using var ms = stream.CanSeek ? new MemoryStream(checked((int)Math.Max(0, stream.Length - stream.Position))) : new MemoryStream();
            await stream.CopyToAsync(ms, 81920, cancellationToken).ConfigureAwait(false);
            return new SporkFile(ms.ToArray(), fileName, contentType);
        }

        /// <summary>Read a file from disk. The file name and (when omitted) the content type come from <paramref name="path"/>.</summary>
        public static async Task<SporkFile> FromPathAsync(string path, string? contentType = null, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("path must be non-empty.", nameof(path));
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
            return await FromStreamAsync(fs, Path.GetFileName(path), contentType, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>Best-effort MIME type for a file name; <c>application/octet-stream</c> when unknown.</summary>
        public static string GuessContentType(string fileName)
        {
            // Not Path.GetExtension: on .NET Framework it throws for characters such as '"'.
            var name = fileName ?? "";
            var dot = name.LastIndexOf('.');
            var ext = dot >= 0 ? name.Substring(dot) : "";
            return ext.Length > 1 && MimeByExtension.TryGetValue(ext, out var mime) ? mime : "application/octet-stream";
        }
    }
}
