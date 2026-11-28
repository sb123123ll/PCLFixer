using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace PCLFixer
{
    public class FixResult
    {
        public bool Success { get; set; }
        public string Message { get; set; }
        public List<string> Details { get; set; } = new List<string>();
    }

    /// <summary>
    /// PCL2 修复引擎：把内置的“已解除下载限制”核心（2.99.0.0）部署到启动器实际加载的位置。
    /// PCL2 主程序是 Native 引导壳（内嵌旧版 2.12.2 托管核心），启动时会优先加载同目录下版本更高的
    /// 热更新核心 ._cache_&lt;主程序名&gt;.exe，因此只需部署该缓存文件，无需改写主程序本体。
    /// </summary>
    public static class PclPatcherEngine
    {
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool SetFileAttributesW(string lpFileName, uint dwFileAttributes);

        public const uint FILE_ATTRIBUTE_NORMAL = 0x80;
        public const uint FILE_ATTRIBUTE_HIDDEN = 0x02;

        private const string CachePrefix = "._cache_";

        /// <summary>已修复核心的特征字符串（UTF-16LE，位于元数据 #US 堆）。</summary>
        private static readonly byte[] PatchedMarker = Encoding.Unicode.GetBytes("选择整合包压缩文件");

        public static void UnlockFile(string filePath)
        {
            if (File.Exists(filePath))
            {
                try
                {
                    SetFileAttributesW(filePath, FILE_ATTRIBUTE_NORMAL);
                    File.SetAttributes(filePath, FileAttributes.Normal);
                }
                catch { }
            }
        }

        public static void SetHidden(string filePath)
        {
            if (File.Exists(filePath))
            {
                try
                {
                    SetFileAttributesW(filePath, FILE_ATTRIBUTE_HIDDEN);
                }
                catch { }
            }
        }

        public static int KillPclProcesses(Action<string> log)
        {
            int killed = 0;
            int currentPid = Process.GetCurrentProcess().Id;
            try
            {
                var processes = Process.GetProcesses();
                foreach (var p in processes)
                {
                    try
                    {
                        if (p.Id == currentPid) continue;

                        string name = p.ProcessName.ToLower();
                        if ((name.Contains("plain craft launcher") || name.Contains("pcl")) && !name.Contains("fixer") && !name.Contains("修复"))
                        {
                            log?.Invoke($"发现正在运行的 PCL 进程: {p.ProcessName} (PID: {p.Id})，正在终止...");
                            p.Kill();
                            p.WaitForExit(3000);
                            killed++;
                        }
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"检查运行中进程时出现提示: {ex.Message}");
            }
            return killed;
        }

        public static void CleanNoticeCaches(Action<string> log)
        {
            try
            {
                string tempDir = Path.GetTempPath();
                string[] files = new string[]
                {
                    Path.Combine(tempDir, @"PCL\Cache\Notice.json"),
                    Path.Combine(tempDir, @"PCL\Cache\Notice.cfg"),
                    Path.Combine(tempDir, @"PCL\Cache\Notice.txt")
                };

                foreach (var f in files)
                {
                    if (File.Exists(f))
                    {
                        try
                        {
                            UnlockFile(f);
                            File.Delete(f);
                            log?.Invoke($"已清理云端下发的停服公告缓存: {f}");
                        }
                        catch (Exception ex)
                        {
                            log?.Invoke($"清理缓存文件 {f} 失败: {ex.Message}");
                        }
                    }
                }
            }
            catch { }
        }

        public static byte[] GetEmbeddedPatchedCache()
        {
            var asm = Assembly.GetExecutingAssembly();
            using (var stream = asm.GetManifestResourceStream("PCLFixer.pcl_cache_payload.gz"))
            {
                if (stream == null)
                    throw new InvalidOperationException("未找到内嵌的修复核心资源包！");
                using (var gz = new GZipStream(stream, CompressionMode.Decompress))
                using (var ms = new MemoryStream())
                {
                    gz.CopyTo(ms);
                    return ms.ToArray();
                }
            }
        }

        public static List<string> FindPclLaunchers(Action<string> log)
        {
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string currentExePath = Process.GetCurrentProcess().MainModule?.FileName ?? "";

            try
            {
                var processes = Process.GetProcesses();
                foreach (var p in processes)
                {
                    try
                    {
                        string fn = p.MainModule?.FileName;
                        if (!string.IsNullOrEmpty(fn) && File.Exists(fn))
                        {
                            if (string.Equals(fn, currentExePath, StringComparison.OrdinalIgnoreCase))
                                continue;

                            string lfn = Path.GetFileName(fn).ToLower();
                            if ((lfn.Contains("plain craft launcher") || lfn.Contains("pcl")) && !lfn.Contains("fixer") && !lfn.Contains("修复"))
                            {
                                found.Add(fn);
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }

            string[] commonRoots = new string[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
                @"D:\",
                @"E:\",
                @"F:\"
            };

            foreach (var root in commonRoots)
            {
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;

                log?.Invoke($"正在扫描常用目录: {root} ...");
                ScanDirectoryQuick(root, found, 0, 3);
            }

            return new List<string>(found);
        }

        private static void ScanDirectoryQuick(string dir, HashSet<string> result, int depth, int maxDepth)
        {
            if (depth > maxDepth) return;
            string currentExePath = Process.GetCurrentProcess().MainModule?.FileName ?? "";

            try
            {
                var files = Directory.GetFiles(dir, "*Plain Craft Launcher*.exe", SearchOption.TopDirectoryOnly);
                foreach (var f in files)
                {
                    if (string.Equals(f, currentExePath, StringComparison.OrdinalIgnoreCase))
                        continue;
                    string fn = Path.GetFileName(f).ToLower();
                    if (fn.Contains("fixer") || fn.Contains("修复"))
                        continue;

                    result.Add(f);
                }

                if (depth < maxDepth)
                {
                    var subdirs = Directory.GetDirectories(dir);
                    foreach (var sub in subdirs)
                    {
                        string name = Path.GetFileName(sub).ToLower();
                        if (name == "$recycle.bin" || name == "system volume information" || name == "windows" || name == "node_modules" || name.StartsWith("."))
                            continue;

                        ScanDirectoryQuick(sub, result, depth + 1, maxDepth);
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// 处理所选 PCL2 文件：把内置修复核心部署到启动器实际加载的核心文件。
        /// 若所选文件本身就是托管核心（含 ._cache_ 缓存核心）则直接覆盖它，否则部署同目录的热更新缓存。
        /// </summary>
        public static FixResult FixPclInstallation(string exePath, Action<string> log)
        {
            var res = new FixResult();

            if (!File.Exists(exePath))
            {
                res.Success = false;
                res.Message = "所选文件不存在！";
                return res;
            }

            string dir = Path.GetDirectoryName(exePath);
            string exeName = Path.GetFileName(exePath);
            bool selectedCache = exeName.StartsWith(CachePrefix, StringComparison.OrdinalIgnoreCase);
            string mainExeName = selectedCache ? exeName.Substring(CachePrefix.Length) : exeName;
            string cachePath = Path.Combine(dir, CachePrefix + mainExeName);

            log?.Invoke($"========== 开始处理: {exePath} ==========");

            try
            {
                UnlockFile(exePath);

                byte[] core = GetEmbeddedPatchedCache();
                log?.Invoke($"已载入内置修复核心（{core.Length:N0} 字节，版本 2.99.0.0）");

                byte[] target = File.ReadAllBytes(exePath);

                if (LooksLikeManagedAssembly(target))
                {
                    // 所选文件本身就是托管核心：直接替换为修复版核心
                    if (ContainsPatchedMarker(target))
                    {
                        log?.Invoke("所选文件已是修复后的核心，无需重复写入。");
                    }
                    else
                    {
                        BackupFile(exePath, log);
                        UnlockFile(exePath);
                        File.WriteAllBytes(exePath, core);
                        log?.Invoke("已把修复核心写入文件本体。");
                    }

                    // 选中主程序（非缓存文件）时，同步部署热更新缓存，保证启动时优先加载
                    if (!selectedCache)
                        DeployCacheCore(cachePath, core, log);
                }
                else
                {
                    // Native 引导壳：不改写主程序，只部署热更新缓存核心
                    log?.Invoke("检测到 Native 引导壳（主程序内嵌旧版核心），不修改主程序本体。");
                    DeployCacheCore(cachePath, core, log);
                }

                CleanNoticeCaches(log);

                res.Success = true;
                res.Message = "修复成功！已部署无下载限制的修复核心，请重新启动 PCL2 进入【下载】页面。";
                log?.Invoke(res.Message);
            }
            catch (Exception ex)
            {
                res.Success = false;
                res.Message = "修复失败: " + ex.Message;
                log?.Invoke(res.Message);
            }

            return res;
        }

        /// <summary>把修复核心部署为热更新缓存文件，并校验写入结果。</summary>
        private static void DeployCacheCore(string cachePath, byte[] core, Action<string> log)
        {
            if (File.Exists(cachePath))
            {
                UnlockFile(cachePath);
                byte[] old = File.ReadAllBytes(cachePath);
                if (old.Length == core.Length && ContainsPatchedMarker(old))
                {
                    log?.Invoke($"热更新核心已是修复版本，跳过重复部署: {cachePath}");
                    SetHidden(cachePath);
                    return;
                }
                BackupFile(cachePath, log);
            }

            UnlockFile(cachePath);
            File.WriteAllBytes(cachePath, core);
            SetHidden(cachePath);

            var info = new FileInfo(cachePath);
            if (info.Length != core.Length)
                throw new IOException($"修复核心写入不完整（{info.Length} / {core.Length} 字节）。");

            log?.Invoke($"已部署修复核心到热更新缓存: {cachePath}");
        }

        /// <summary>首次处理时备份原文件，已存在备份则不覆盖，避免破坏原始文件。</summary>
        private static void BackupFile(string path, Action<string> log)
        {
            try
            {
                string bak = path + ".bak";
                if (File.Exists(path) && !File.Exists(bak))
                {
                    File.Copy(path, bak, true);
                    log?.Invoke($"已备份原文件: {bak}");
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"备份失败（不影响修复）: {ex.Message}");
            }
        }

        /// <summary>判断文件本身是否为 .NET 托管程序集（PE + 非空 CLR 运行时头）。</summary>
        private static bool LooksLikeManagedAssembly(byte[] data)
        {
            try
            {
                if (data.Length < 0x100 || data[0] != 0x4D || data[1] != 0x5A) return false;

                int pe = BitConverter.ToInt32(data, 0x3C);
                if (pe <= 0 || pe + 0x9C > data.Length) return false;
                if (data[pe] != 0x50 || data[pe + 1] != 0x45 || data[pe + 2] != 0 || data[pe + 3] != 0) return false;

                ushort magic = BitConverter.ToUInt16(data, pe + 0x18);
                int dataDir = pe + 0x18 + (magic == 0x20B ? 112 : 96);
                int clr = dataDir + 14 * 8; // 数据目录 14 = CLR 运行时头
                if (clr + 8 > data.Length) return false;

                return BitConverter.ToUInt32(data, clr + 4) != 0;
            }
            catch
            {
                return false;
            }
        }

        private static bool ContainsPatchedMarker(byte[] data)
        {
            return IndexOfSequence(data, PatchedMarker) >= 0;
        }

        private static int IndexOfSequence(byte[] buffer, byte[] pattern)
        {
            int end = buffer.Length - pattern.Length;
            byte p0 = pattern[0];
            for (int i = 0; i <= end; i++)
            {
                if (buffer[i] != p0) continue;

                bool match = true;
                for (int j = 1; j < pattern.Length; j++)
                {
                    if (buffer[i + j] != pattern[j])
                    {
                        match = false;
                        break;
                    }
                }
                if (match) return i;
            }
            return -1;
        }
    }
}
