using System.Collections.Concurrent;

namespace PcAgent;

public sealed class FileExplorerService
{
    private readonly ConcurrentDictionary<string, UploadSession> _uploads = new();

    public sealed record DriveEntry(string Name, string Label, long FreeMb, long TotalMb);
    public sealed record PlaceEntry(string Name, string Path);
    public sealed record FileItemEntry(string Name, string FullPath, bool IsDir, long Size, string ModifiedUtc);

    public sealed record ListResult(
        string Path,
        string Parent,
        List<FileItemEntry> Entries,
        string? Error);

    private sealed class UploadSession : IDisposable
    {
        public string TempPath { get; }
        public string FinalPath { get; }
        public FileStream Stream { get; }

        public UploadSession(string tempPath, string finalPath)
        {
            TempPath = tempPath;
            FinalPath = finalPath;
            Stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
        }

        public void Dispose() => Stream.Dispose();
    }

    public (List<DriveEntry> Drives, List<PlaceEntry> Places) GetRoots()
    {
        var drives = new List<DriveEntry>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady) continue;
                drives.Add(new DriveEntry(
                    d.Name,
                    string.IsNullOrWhiteSpace(d.VolumeLabel) ? d.DriveType.ToString() : d.VolumeLabel,
                    d.AvailableFreeSpace / (1024 * 1024),
                    d.TotalSize / (1024 * 1024)));
            }
            catch { }
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var places = new List<PlaceEntry>
        {
            new("Desktop", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)),
            new("Downloads", Path.Combine(userProfile, "Downloads")),
            new("Documents", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
            new("Pictures", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)),
            new("User Home", userProfile)
        };
        places = places.Where(p => Directory.Exists(p.Path)).ToList();
        return (drives, places);
    }

    public ListResult ListDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new ListResult("", "", [], null);

        try
        {
            var full = Path.GetFullPath(path);
            if (!Directory.Exists(full))
                return new ListResult(full, GetParentSafe(full), [], $"Folder not found: {full}");

            var dirInfo = new DirectoryInfo(full);
            var entries = new List<FileItemEntry>();

            foreach (var sub in dirInfo.EnumerateDirectories())
            {
                try
                {
                    entries.Add(new FileItemEntry(
                        sub.Name,
                        sub.FullName,
                        IsDir: true,
                        Size: 0,
                        ModifiedUtc: sub.LastWriteTimeUtc.ToString("yyyy-MM-dd HH:mm")));
                }
                catch { }
            }

            foreach (var file in dirInfo.EnumerateFiles())
            {
                try
                {
                    entries.Add(new FileItemEntry(
                        file.Name,
                        file.FullName,
                        IsDir: false,
                        Size: file.Length,
                        ModifiedUtc: file.LastWriteTimeUtc.ToString("yyyy-MM-dd HH:mm")));
                }
                catch { }
            }

            entries.Sort((a, b) =>
            {
                var c = b.IsDir.CompareTo(a.IsDir);
                return c != 0 ? c : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            });

            return new ListResult(full, GetParentSafe(full), entries, null);
        }
        catch (Exception ex)
        {
            return new ListResult(path, GetParentSafe(path), [], ex.Message);
        }
    }

    public (bool Ok, string Message) CreateFolder(string parentPath, string name)
    {
        try
        {
            var cleanName = Path.GetFileName(name.Trim());
            if (string.IsNullOrEmpty(cleanName)) return (false, "Invalid folder name.");
            var target = Path.Combine(parentPath, cleanName);
            Directory.CreateDirectory(target);
            return (true, $"Created {target}");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public (bool Ok, string Message) Rename(string path, string newName)
    {
        try
        {
            var cleanName = Path.GetFileName(newName.Trim());
            if (string.IsNullOrEmpty(cleanName)) return (false, "Invalid name.");
            var parent = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(parent)) return (false, "Cannot rename root.");
            var dest = Path.Combine(parent, cleanName);

            if (Directory.Exists(path))
                Directory.Move(path, dest);
            else if (File.Exists(path))
                File.Move(path, dest);
            else
                return (false, "Item not found.");

            return (true, $"Renamed to {cleanName}");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public (bool Ok, string Message) CopyOrMove(string srcPath, string destDir, bool move)
    {
        try
        {
            if (!Directory.Exists(destDir)) return (false, "Destination folder not found.");
            var name = Path.GetFileName(srcPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrEmpty(name)) return (false, "Invalid source.");

            var destPath = Path.Combine(destDir, name);
            if (string.Equals(Path.GetFullPath(srcPath), Path.GetFullPath(destPath), StringComparison.OrdinalIgnoreCase))
            {
                if (move) return (true, "Already in destination.");
                destPath = GetUniqueCopyPath(destDir, name);
            }

            if (File.Exists(srcPath))
            {
                if (move)
                    File.Move(srcPath, destPath, overwrite: true);
                else
                    File.Copy(srcPath, destPath, overwrite: true);
                return (true, $"{(move ? "Moved" : "Copied")} to {destPath}");
            }

            if (Directory.Exists(srcPath))
            {
                var fullSrc = Path.GetFullPath(srcPath).TrimEnd('\\') + "\\";
                var fullDest = Path.GetFullPath(destPath).TrimEnd('\\') + "\\";
                if (fullDest.StartsWith(fullSrc, StringComparison.OrdinalIgnoreCase))
                    return (false, "Cannot copy/move folder into itself.");

                if (move && Path.GetPathRoot(fullSrc) == Path.GetPathRoot(fullDest))
                {
                    Directory.Move(srcPath, destPath);
                }
                else
                {
                    CopyDirectoryRecursive(srcPath, destPath);
                    if (move) Directory.Delete(srcPath, recursive: true);
                }
                return (true, $"{(move ? "Moved" : "Copied")} folder to {destPath}");
            }

            return (false, "Source item not found.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public (bool Ok, string Message) Delete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                return (true, $"Deleted {Path.GetFileName(path)}");
            }
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
                return (true, $"Deleted folder {Path.GetFileName(path)}");
            }
            return (false, "Item not found.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public (bool Ok, string? Error) StartUpload(string transferId, string destDir, string fileName)
    {
        try
        {
            Directory.CreateDirectory(destDir);
            var safeName = Path.GetFileName(fileName);
            if (string.IsNullOrWhiteSpace(safeName)) safeName = $"upload-{DateTime.UtcNow:yyyyMMddHHmmss}.bin";
            var finalPath = Path.Combine(destDir, safeName);
            var tempPath = finalPath + ".part_" + transferId;

            var session = new UploadSession(tempPath, finalPath);
            _uploads[transferId] = session;
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task<(bool Completed, string? SavedPath, string? Error)> HandleUploadChunkAsync(
        string transferId,
        byte[] chunk,
        bool isLast)
    {
        if (!_uploads.TryGetValue(transferId, out var session))
            return (true, null, "Unknown upload session.");

        try
        {
            if (chunk.Length > 0)
            {
                await session.Stream.WriteAsync(chunk);
            }

            if (!isLast) return (false, null, null);

            _uploads.TryRemove(transferId, out _);
            await session.Stream.FlushAsync();
            session.Dispose();

            File.Move(session.TempPath, session.FinalPath, overwrite: true);
            return (true, session.FinalPath, null);
        }
        catch (Exception ex)
        {
            _uploads.TryRemove(transferId, out _);
            session.Dispose();
            try { if (File.Exists(session.TempPath)) File.Delete(session.TempPath); } catch { }
            return (true, null, ex.Message);
        }
    }

    public void CancelAllUploads()
    {
        foreach (var kv in _uploads)
        {
            if (_uploads.TryRemove(kv.Key, out var session))
            {
                session.Dispose();
                try { if (File.Exists(session.TempPath)) File.Delete(session.TempPath); } catch { }
            }
        }
    }

    private static string GetParentSafe(string path)
    {
        try
        {
            var p = Directory.GetParent(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            return p?.FullName ?? "";
        }
        catch
        {
            return "";
        }
    }

    private static string GetUniqueCopyPath(string dir, string name)
    {
        var baseName = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (var i = 1; i < 1000; i++)
        {
            var candidate = Path.Combine(dir, $"{baseName} - Copy{(i == 1 ? "" : $" ({i})")}{ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
        return Path.Combine(dir, $"{baseName}_{Guid.NewGuid():N}{ext}");
    }

    private static void CopyDirectoryRecursive(string srcDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.GetFiles(srcDir))
        {
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
        }
        foreach (var sub in Directory.GetDirectories(srcDir))
        {
            CopyDirectoryRecursive(sub, Path.Combine(destDir, Path.GetFileName(sub)));
        }
    }
}
