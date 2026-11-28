using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using DiskScope.Scanner;

namespace DiskScope;

internal static class ScanReport
{
    public static void Write(string path, ScanResult scan, CancellationToken cancellation)
    {
        string draft = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(draft, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            {
                string extension = Path.GetExtension(path).ToLowerInvariant();
                if (extension == ".json")
                    WriteJson(stream, scan, cancellation);
                else
                {
                    using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), 65536);
                    if (extension == ".csv")
                        WriteCsv(writer, scan, cancellation);
                    else if (extension == ".html" || extension == ".htm")
                        WriteHtml(writer, scan, cancellation);
                    else
                        throw new ArgumentException("Choose a CSV, JSON, or HTML filename.", nameof(path));
                }
            }
            cancellation.ThrowIfCancellationRequested();
            File.Move(draft, path, overwrite: true);
        }
        finally
        {
            File.Delete(draft);
        }
    }

    private static void WriteCsv(TextWriter writer, ScanResult scan, CancellationToken cancellation)
    {
        writer.WriteLine("Id,ParentId,Type,Path,AllocatedBytes,LogicalBytes,Files,ModifiedUtc,Reason");
        for (int id = 0; id < scan.Count; id++)
        {
            if ((id & 1023) == 0)
                cancellation.ThrowIfCancellationRequested();
            var node = scan[id];
            writer.WriteLine(FormattableString.Invariant(
                $"{id},{node.ParentId},{(node.IsFolder ? "Folder" : "File")},{Csv(scan.PathOf(id))},{node.AllocatedBytes},{node.LogicalBytes},{node.FileCount},{Modified(node.ModifiedFileTime)},"));
        }
        foreach (var omitted in scan.Skipped)
        {
            cancellation.ThrowIfCancellationRequested();
            writer.WriteLine($",,Skipped,{Csv(omitted.Path)},,,,,{Csv(omitted.Reason)}");
        }
    }

    private static string Csv(string value)
    {
        if (value.Length > 0 && ("=+-@\t\r\n".Contains(value[0]) ||
            (value.TrimStart() is { Length: > 0 } trimmed && "=+-@".Contains(trimmed[0]))))
            value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private static void WriteJson(Stream stream, ScanResult scan, CancellationToken cancellation)
    {
        using var writer = new Utf8JsonWriter(stream);
        writer.WriteStartObject();
        writer.WriteString("root", scan.RootPath);
        writer.WriteStartArray("items");
        for (int id = 0; id < scan.Count; id++)
        {
            if ((id & 1023) == 0)
                cancellation.ThrowIfCancellationRequested();
            var node = scan[id];
            writer.WriteStartObject();
            writer.WriteNumber("id", id);
            writer.WriteNumber("parentId", node.ParentId);
            writer.WriteString("name", node.Name);
            writer.WriteBoolean("isFolder", node.IsFolder);
            writer.WriteNumber("allocatedBytes", node.AllocatedBytes);
            writer.WriteNumber("logicalBytes", node.LogicalBytes);
            writer.WriteNumber("files", node.FileCount);
            writer.WriteString("modifiedUtc", Modified(node.ModifiedFileTime));
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteStartArray("skipped");
        foreach (var omitted in scan.Skipped)
        {
            cancellation.ThrowIfCancellationRequested();
            writer.WriteStartObject();
            writer.WriteString("path", omitted.Path);
            writer.WriteString("reason", omitted.Reason);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteHtml(TextWriter writer, ScanResult scan, CancellationToken cancellation)
    {
        writer.WriteLine("""
            <!doctype html><html lang="en"><meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1"><title>DiskScope report</title>
            <style>body{font:15px system-ui;color:#202a3d;margin:2rem}table{border-collapse:collapse;width:100%;text-align:left}
            th,td{padding:.45rem .6rem;border-bottom:1px solid #dce1e9}th{background:#e9edf7;position:sticky;top:0}
            td:first-child{overflow-wrap:anywhere}td:nth-child(n+3){white-space:nowrap}p{color:#4d5a70}</style>
            <h1>DiskScope report</h1>
            """);
        writer.WriteLine($"<p>{WebUtility.HtmlEncode(scan.RootPath)} · {scan[0].FileCount:N0} files · {Display.Bytes(scan[0].AllocatedBytes)} on disk</p>");
        writer.WriteLine("<table><thead><tr><th>Path</th><th>Type</th><th>Size on disk</th><th>Logical size</th><th>Files</th><th>Modified (UTC)</th></tr></thead><tbody>");
        for (int id = 0; id < scan.Count; id++)
        {
            if ((id & 1023) == 0)
                cancellation.ThrowIfCancellationRequested();
            var node = scan[id];
            writer.WriteLine($"<tr><td>{WebUtility.HtmlEncode(scan.PathOf(id))}</td><td>{(node.IsFolder ? "Folder" : "File")}</td><td>{Display.Bytes(node.AllocatedBytes)}</td><td>{Display.Bytes(node.LogicalBytes)}</td><td>{node.FileCount:N0}</td><td>{Modified(node.ModifiedFileTime)}</td></tr>");
        }
        writer.WriteLine("</tbody></table>");
        if (scan.Skipped.Count > 0)
        {
            writer.WriteLine("<h2>Skipped</h2><ul>");
            foreach (var omitted in scan.Skipped)
            {
                cancellation.ThrowIfCancellationRequested();
                writer.WriteLine($"<li>{WebUtility.HtmlEncode(omitted.Path)} · {WebUtility.HtmlEncode(omitted.Reason)}</li>");
            }
            writer.WriteLine("</ul>");
        }
        writer.WriteLine("</html>");
    }

    private static string Modified(long fileTime) => fileTime <= 0 ? "" :
        DateTime.FromFileTimeUtc(fileTime).ToString("O", CultureInfo.InvariantCulture);
}
