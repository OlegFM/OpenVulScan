namespace OpenVulScan;

/// <summary>
/// One entry of <c>git diff --name-status</c>: the status letter (<c>A C D M R T U</c>), the repo-relative path
/// (the new path for renames and copies) and, for <c>R</c>/<c>C</c> only, the old path.
/// </summary>
internal sealed record GitChange(char Status, string Path, string? OldPath);

/// <summary>
/// A blob decoded to text. <see cref="WideEncoding"/>: it started with a UTF-16 or UTF-32 byte order mark, so git's
/// byte-level line numbers need not match the text's lines.
/// </summary>
internal sealed record GitBlobText(string Text, bool WideEncoding);

/// <summary>
/// Line changes of one file in a unified diff. Line numbers are 1-based: added lines in new-side numbering,
/// removed lines in old-side numbering. <see cref="Path"/> is the new path (the old one for a deleted file);
/// <see cref="OldPath"/> is set only when the file was renamed or copied. A type change (<c>T</c>) is one entry:
/// every old-side line removed, every new-side line added.
/// </summary>
internal sealed record GitFileLineChanges(
    string Path,
    string? OldPath,
    IReadOnlySet<int> AddedLines,
    IReadOnlySet<int> RemovedLines);
