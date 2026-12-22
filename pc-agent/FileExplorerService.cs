using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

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

    public sealed record DeleteResult(bool Ok, string Message, bool CanForceDelete = false, string TargetPath = "");

    public DeleteResult Delete(string path, bool closeLockingApps = false)
    {
        try
        {
            if (!File.Exists(path) && !Directory.Exists(path))
                return new DeleteResult(false, "Item not found.", false, path);

            var attemptErr = TryDeleteClearingAttributes(path);
            if (attemptErr is null)
            {
                return new DeleteResult(true, $"Deleted {Path.GetFileName(path)}", false, path);
            }

            // Inspect which processes lock this file/folder using Windows Restart Manager
            var probeFiles = CollectProbeFiles(path);
            var locking = RestartManagerHelper.GetLockingProcesses(probeFiles);
            var killable = locking.Where(IsSafeUserProcessToClose).ToList();

            if (closeLockingApps && killable.Count > 0)
            {
                foreach (var lp in killable)
                {
                    TryCloseUserProcess(lp.Pid);
                }
                Thread.Sleep(350);

                var retryErr = TryDeleteClearingAttributes(path);
                if (retryErr is null)
                {
                    return new DeleteResult(true, $"Closed locking app(s) and deleted {Path.GetFileName(path)}", false, path);
                }
                attemptErr = retryErr;
            }

            if (killable.Count > 0)
            {
                var names = string.Join(", ", killable.Select(p => $"{p.Name} ({p.Pid})").Distinct());
                return new DeleteResult(false, $"In use by: {names}", true, path);
            }

            if (locking.Count > 0)
            {
                var sysNames = string.Join(", ", locking.Select(p => $"{p.Name} ({p.Pid})").Distinct());
                return new DeleteResult(false, $"Protected or in use by system: {sysNames}", false, path);
            }

            return new DeleteResult(false, attemptErr.Message, false, path);
        }
        catch (Exception ex)
        {
            return new DeleteResult(false, ex.Message, false, path);
        }
    }

    private static Exception? TryDeleteClearingAttributes(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
                return null;
            }

            if (Directory.Exists(path))
            {
                ClearAttributesRecursive(path);
                Directory.Delete(path, recursive: true);
                return null;
            }
            return null;
        }
        catch (Exception ex)
        {
            // Best-effort partial cleanup inside folder before returning error
            if (Directory.Exists(path))
            {
                DeleteBestEffort(path);
                if (!Directory.Exists(path)) return null;
            }
            return ex;
        }
    }

    private static void ClearAttributesRecursive(string dir)
    {
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
        }
        foreach (var sub in Directory.EnumerateDirectories(dir))
        {
            try { File.SetAttributes(sub, FileAttributes.Normal); } catch { }
            ClearAttributesRecursive(sub);
        }
        try { File.SetAttributes(dir, FileAttributes.Normal); } catch { }
    }

    private static void DeleteBestEffort(string dir)
    {
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            try
            {
                File.SetAttributes(file, FileAttributes.Normal);
                File.Delete(file);
            }
            catch { }
        }
        foreach (var sub in Directory.EnumerateDirectories(dir))
        {
            DeleteBestEffort(sub);
            try { Directory.Delete(sub, false); } catch { }
        }
        try { Directory.Delete(dir, false); } catch { }
    }

    private static List<string> CollectProbeFiles(string path)
    {
        if (File.Exists(path)) return [path];
        if (!Directory.Exists(path)) return [];
        return Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Take(64).ToList();
    }

    private static readonly HashSet<string> ProtectedProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "smss", "csrss", "wininit", "services", "lsass",
        "winlogon", "svchost", "dwm", "explorer", "PcAgent", "fontdrvhost"
    };

    private static bool IsSafeUserProcessToClose(LockingProc proc)
    {
        if (proc.Pid <= 4 || proc.Pid == Environment.ProcessId) return false;
        if (ProtectedProcessNames.Contains(proc.ProcessName)) return false;
        try
        {
            using var p = Process.GetProcessById(proc.Pid);
            if (ProtectedProcessNames.Contains(p.ProcessName)) return false;
            var exe = p.MainModule?.FileName ?? "";
            if (exe.StartsWith(Environment.SystemDirectory, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void TryCloseUserProcess(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited) return;
            p.CloseMainWindow();
            if (!p.WaitForExit(300))
            {
                p.Kill(entireProcessTree: true);
                p.WaitForExit(500);
            }
        }
        catch { }
    }

    private sealed record LockingProc(int Pid, string Name, string ProcessName);

    private static class RestartManagerHelper
    {
        private const int RmRebootReasonNone = 0;

        [StructLayout(LayoutKind.Sequential)]
        private struct FILETIME { public uint dwLowDateTime, dwHighDateTime; }

        [StructLayout(LayoutKind.Sequential)]
        private struct RM_UNIQUE_PROCESS
        {
            public int dwProcessId;
            public FILETIME ProcessStartTime;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct RM_PROCESS_INFO
        {
            public RM_UNIQUE_PROCESS Process;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string strAppName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
            public string strServiceShortName;
            public int ApplicationType;
            public uint AppStatus;
            public uint TSSessionId;
            [MarshalAs(UnmanagedType.Bool)]
            public bool bRestartable;
        }

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, StringBuilder strSessionKey);

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern int RmRegisterResources(
            uint pSessionHandle,
            uint nFiles,
            string[] rgsFileNames,
            uint nApplications,
            [In] RM_UNIQUE_PROCESS[]? rgApplications,
            uint nServices,
            string[]? rgsServiceNames);

        [DllImport("rstrtmgr.dll")]
        private static extern int RmGetList(
            uint dwSessionHandle,
            out uint pnProcInfoNeeded,
            ref uint pnProcInfo,
            [In, Out] RM_PROCESS_INFO[]? rgAffectedApps,
            ref uint lpdwRebootReasons);

        [DllImport("rstrtmgr.dll")]
        private static extern int RmEndSession(uint pSessionHandle);

        public static List<LockingProc> GetLockingProcesses(List<string> files)
        {
            var result = new List<LockingProc>();
            if (files.Count == 0) return result;

            var key = new StringBuilder(Guid.NewGuid().ToString("N"));
            if (RmStartSession(out var handle, 0, key) != 0) return result;
            try
            {
                if (RmRegisterResources(handle, (uint)files.Count, files.ToArray(), 0, null, 0, null) != 0)
                    return result;

                uint needed = 0, count = 0, reason = RmRebootReasonNone;
                var rc = RmGetList(handle, out needed, ref count, null, ref reason);
                if (rc == 234 /* ERROR_MORE_DATA */ && needed > 0)
                {
                    var infos = new RM_PROCESS_INFO[needed];
                    count = needed;
                    if (RmGetList(handle, out needed, ref count, infos, ref reason) == 0)
                    {
                        for (var i = 0; i < count; i++)
                        {
                            var pid = infos[i].Process.dwProcessId;
                            var procName = "";
                            try { procName = Process.GetProcessById(pid).ProcessName; } catch { }
                            var appName = string.IsNullOrWhiteSpace(infos[i].strAppName) ? procName : infos[i].strAppName;
                            result.Add(new LockingProc(pid, appName, procName));
                        }
                    }
                }
            }
            catch { }
            finally
            {
                RmEndSession(handle);
            }
            return result;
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
