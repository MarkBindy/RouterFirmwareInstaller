using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace RouterFirmwareInstaller
{
    internal sealed class PluginCatalogRoot
    {
        public int schemaVersion { get; set; }
        public string generated { get; set; }
        public string note { get; set; }
        public List<PluginCategory> categories { get; set; }
        public List<PluginEntry> plugins { get; set; }
    }

    internal sealed class PluginCategory
    {
        public string id { get; set; }
        public string name { get; set; }
        public int order { get; set; }
    }

    internal sealed class PluginEntry
    {
        public string id { get; set; }
        public string name { get; set; }
        public string desc { get; set; }
        public string category { get; set; }
        public string sourceType { get; set; }
        public List<string> aliases { get; set; }
        public string zhPkg { get; set; }
        public List<string> conflicts { get; set; }
        public int minOverlayMb { get; set; }
        public string archFilter { get; set; }
        public string riskLevel { get; set; }
        public string notes { get; set; }

        public bool MatchesQuery(string query)
        {
            if (string.IsNullOrEmpty(query)) return true;
            string q = query.Trim().ToLowerInvariant();
            if (q.Length == 0) return true;
            if (ContainsIgnoreCase(id, q) || ContainsIgnoreCase(name, q) ||
                ContainsIgnoreCase(desc, q) || ContainsIgnoreCase(notes, q))
            {
                return true;
            }
            if (aliases != null)
            {
                for (int i = 0; i < aliases.Count; i++)
                {
                    if (ContainsIgnoreCase(aliases[i], q)) return true;
                }
            }
            return false;
        }

        private static bool ContainsIgnoreCase(string source, string lowerNeedle)
        {
            if (string.IsNullOrEmpty(source)) return false;
            return source.ToLowerInvariant().Contains(lowerNeedle);
        }
    }

    internal sealed class PluginRow : INotifyPropertyChanged
    {
        private bool isSelected;
        private string conflictBadgeText;

        public event PropertyChangedEventHandler PropertyChanged;

        public PluginEntry Entry { get; set; }

        public bool IsSelected
        {
            get { return isSelected; }
            set
            {
                if (isSelected != value)
                {
                    isSelected = value;
                    Notify("IsSelected");
                }
            }
        }

        public string ConflictBadgeText
        {
            get { return conflictBadgeText ?? ""; }
            set
            {
                string next = value ?? "";
                if (!string.Equals(conflictBadgeText, next, StringComparison.Ordinal))
                {
                    conflictBadgeText = next;
                    Notify("ConflictBadgeText");
                    Notify("HasConflictHint");
                    Notify("ToolTipText");
                }
            }
        }

        public string DisplayTitle { get { return Entry.name + "  (" + Entry.id + ")"; } }
        public string DisplayDesc { get { return Entry.desc ?? ""; } }
        public bool HasConflictHint { get { return !string.IsNullOrEmpty(conflictBadgeText); } }

        public string BadgeKind
        {
            get
            {
                if (string.Equals(Entry.riskLevel, "high", StringComparison.OrdinalIgnoreCase)) return "high";
                if (string.Equals(Entry.sourceType, "builtin_only", StringComparison.OrdinalIgnoreCase)) return "builtin";
                if (string.Equals(Entry.sourceType, "third_party", StringComparison.OrdinalIgnoreCase)) return "third_party";
                return "official";
            }
        }

        public string BadgeText
        {
            get
            {
                string kind = BadgeKind;
                if (kind == "high") return "高危";
                if (kind == "builtin") return "内置/慎装";
                if (kind == "third_party") return "第三方源";
                return "官方源";
            }
        }

        public string ToolTipText
        {
            get
            {
                var sb = new StringBuilder();
                sb.Append(Entry.name).Append("（").Append(Entry.id).Append("）\n").Append(Entry.desc);
                if (string.Equals(Entry.sourceType, "third_party", StringComparison.OrdinalIgnoreCase))
                    sb.Append("\n来源：官方原版源通常不含此包，需固件已配置第三方源或使用离线安装包");
                else if (string.Equals(Entry.sourceType, "builtin_only", StringComparison.OrdinalIgnoreCase))
                    sb.Append("\n来源：特定固件已内置（如 iStoreOS），不建议在原版固件强装");
                else
                    sb.Append("\n来源：OpenWrt / ImmortalWrt 官方软件源通常内置，可直接在线安装");
                if (Entry.minOverlayMb > 0) sb.Append("\n建议可用空间：≥ ").Append(Entry.minOverlayMb).Append(" MB");
                if (!string.IsNullOrEmpty(conflictBadgeText))
                    sb.Append("\n冲突状态：").Append(conflictBadgeText);
                if (!string.IsNullOrEmpty(Entry.notes))
                    sb.Append("\n提示：").Append(Entry.notes);
                return sb.ToString();
            }
        }

        private void Notify(string name)
        {
            var handler = PropertyChanged;
            if (handler != null) handler(this, new PropertyChangedEventArgs(name));
        }
    }

    internal sealed class PluginNoticeItem
    {
        public string Title { get; set; }
        public string Detail { get; set; }
    }

    internal sealed class PluginBatchCheckResult
    {
        public List<string> Errors { get; private set; }
        public List<PluginNoticeItem> HighRiskItems { get; private set; }
        public List<PluginNoticeItem> BuiltinItems { get; private set; }
        public List<string> OfficialNames { get; private set; }
        public List<string> ThirdPartyNames { get; private set; }
        public List<string> CustomNames { get; private set; }
        public int DuplicateCustomCount { get; set; }
        public int TotalUniqueCount { get { return OfficialCount + ThirdPartyCount + BuiltinCount + CustomNames.Count; } }
        public int OfficialCount { get; set; }
        public int ThirdPartyCount { get; set; }
        public int BuiltinCount { get; set; }
        public int HighRiskCount { get; set; }
        public long EstimatedMinOverlayMb { get; set; }

        public PluginBatchCheckResult()
        {
            Errors = new List<string>();
            HighRiskItems = new List<PluginNoticeItem>();
            BuiltinItems = new List<PluginNoticeItem>();
            OfficialNames = new List<string>();
            ThirdPartyNames = new List<string>();
            CustomNames = new List<string>();
        }

        public int WarningCount { get { return HighRiskItems.Count + BuiltinItems.Count; } }
        public bool CanProceed { get { return Errors.Count == 0; } }

        public string BuildCompactSummary()
        {
            var parts = new List<string>();
            if (OfficialCount > 0) parts.Add("官方源 " + OfficialCount);
            if (ThirdPartyCount > 0) parts.Add("第三方源 " + ThirdPartyCount);
            if (BuiltinCount > 0) parts.Add("内置/慎装 " + BuiltinCount);
            if (HighRiskCount > 0) parts.Add("高危 " + HighRiskCount);
            if (CustomNames.Count > 0) parts.Add("自定义 " + CustomNames.Count);
            string baseInfo = parts.Count > 0 ? string.Join(" · ", parts.ToArray()) : "无";
            string text = baseInfo + " · 预计 ≥ " + EstimatedMinOverlayMb + " MB";
            if (Errors.Count > 0)
                return "存在 " + Errors.Count + " 项阻断冲突（点「仅预检冲突与空间」查看详情）";
            if (WarningCount > 0)
                return text + " · 含 " + WarningCount + " 项高危/慎装提示";
            return text + " · 可直接安装";
        }
    }

    internal static class PluginCatalog
    {
        private static readonly Regex SafePackageNameRegex = new Regex("^[A-Za-z0-9][A-Za-z0-9._+-]{0,63}$");

        public static bool IsSafePackageName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            return SafePackageNameRegex.IsMatch(name);
        }

        public static PluginCatalogRoot Load()
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("PluginCatalog"))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                var serializer = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
                var root = serializer.Deserialize<PluginCatalogRoot>(reader.ReadToEnd());
                if (root == null) root = new PluginCatalogRoot();
                if (root.categories == null) root.categories = new List<PluginCategory>();
                if (root.plugins == null) root.plugins = new List<PluginEntry>();
                root.categories.Sort(CompareCategories);
                return root;
            }
        }

        public static string LoadRunnerScript()
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("OnlinePluginsRunner"))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                return reader.ReadToEnd().Replace("\r\n", "\n");
            }
        }

        public static PluginEntry FindById(PluginCatalogRoot catalog, string pkgId)
        {
            if (catalog == null || catalog.plugins == null || string.IsNullOrEmpty(pkgId)) return null;
            for (int i = 0; i < catalog.plugins.Count; i++)
            {
                var item = catalog.plugins[i];
                if (item != null && string.Equals(item.id, pkgId, StringComparison.OrdinalIgnoreCase))
                    return item;
            }
            return null;
        }

        public static string FormatDisplay(PluginCatalogRoot catalog, string pkgId)
        {
            var entry = FindById(catalog, pkgId);
            if (entry != null && !string.IsNullOrEmpty(entry.name))
                return entry.name + "（" + entry.id + "）";
            return pkgId ?? "";
        }

        public static string FormatShortName(PluginCatalogRoot catalog, string pkgId)
        {
            var entry = FindById(catalog, pkgId);
            if (entry != null && !string.IsNullOrEmpty(entry.name))
                return entry.name;
            return pkgId ?? "";
        }

        public static List<string> GetSymmetricConflicts(PluginCatalogRoot catalog, string pkgId)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (catalog == null || catalog.plugins == null || string.IsNullOrEmpty(pkgId)) return result;

            var target = FindById(catalog, pkgId);
            if (target != null && target.conflicts != null)
            {
                for (int i = 0; i < target.conflicts.Count; i++)
                {
                    string c = target.conflicts[i];
                    if (!string.IsNullOrEmpty(c) && !string.Equals(c, pkgId, StringComparison.OrdinalIgnoreCase) && seen.Add(c))
                        result.Add(c);
                }
            }

            for (int i = 0; i < catalog.plugins.Count; i++)
            {
                var other = catalog.plugins[i];
                if (other == null || other.conflicts == null || string.Equals(other.id, pkgId, StringComparison.OrdinalIgnoreCase))
                    continue;
                for (int j = 0; j < other.conflicts.Count; j++)
                {
                    if (string.Equals(other.conflicts[j], pkgId, StringComparison.OrdinalIgnoreCase) && seen.Add(other.id))
                        result.Add(other.id);
                }
            }
            return result;
        }

        public static PluginBatchCheckResult CheckSelection(
            PluginCatalogRoot catalog,
            IList<PluginEntry> selectedEntries,
            IList<string> customPackages)
        {
            var result = new PluginBatchCheckResult();
            var selectedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (selectedEntries != null)
            {
                for (int i = 0; i < selectedEntries.Count; i++)
                {
                    var item = selectedEntries[i];
                    if (item == null) continue;
                    if (!IsSafePackageName(item.id))
                    {
                        result.Errors.Add("非法包名：" + item.id);
                        continue;
                    }
                    if (!selectedIds.Add(item.id))
                    {
                        continue;
                    }
                    result.EstimatedMinOverlayMb += (item.minOverlayMb > 0 ? item.minOverlayMb : 2);

                    if (string.Equals(item.riskLevel, "high", StringComparison.OrdinalIgnoreCase))
                    {
                        result.HighRiskCount++;
                        result.HighRiskItems.Add(new PluginNoticeItem
                        {
                            Title = FormatDisplay(catalog, item.id),
                            Detail = string.IsNullOrEmpty(item.notes) ? "涉及底层高风险操作，请先备份数据。" : item.notes
                        });
                    }

                    if (string.Equals(item.sourceType, "builtin_only", StringComparison.OrdinalIgnoreCase))
                    {
                        result.BuiltinCount++;
                        result.BuiltinItems.Add(new PluginNoticeItem
                        {
                            Title = FormatDisplay(catalog, item.id),
                            Detail = string.IsNullOrEmpty(item.notes) ? "仅建议兼容固件内置使用。" : item.notes
                        });
                    }
                    else if (string.Equals(item.sourceType, "third_party", StringComparison.OrdinalIgnoreCase))
                    {
                        result.ThirdPartyCount++;
                        result.ThirdPartyNames.Add(FormatShortName(catalog, item.id));
                    }
                    else
                    {
                        result.OfficialCount++;
                        result.OfficialNames.Add(FormatShortName(catalog, item.id));
                    }
                }
            }

            if (customPackages != null)
            {
                for (int i = 0; i < customPackages.Count; i++)
                {
                    string custom = (customPackages[i] ?? "").Trim();
                    if (custom.Length == 0) continue;
                    if (!IsSafePackageName(custom))
                    {
                        result.Errors.Add("自定义包名不合法：" + custom);
                        continue;
                    }
                    if (selectedIds.Add(custom))
                    {
                        result.CustomNames.Add(custom);
                        result.EstimatedMinOverlayMb += 2;
                    }
                    else
                    {
                        result.DuplicateCustomCount++;
                    }
                }
            }

            var reportedPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var idList = new List<string>(selectedIds);
            for (int i = 0; i < idList.Count; i++)
            {
                string id = idList[i];
                var conflicts = GetSymmetricConflicts(catalog, id);
                for (int j = 0; j < conflicts.Count; j++)
                {
                    string conflictId = conflicts[j];
                    if (!selectedIds.Contains(conflictId)) continue;
                    string a = string.Compare(id, conflictId, StringComparison.OrdinalIgnoreCase) <= 0 ? id : conflictId;
                    string b = string.Compare(id, conflictId, StringComparison.OrdinalIgnoreCase) <= 0 ? conflictId : id;
                    string pairKey = a + "|" + b;
                    if (reportedPairs.Add(pairKey))
                    {
                        result.Errors.Add("互斥冲突：" + FormatDisplay(catalog, a) + " 与 " + FormatDisplay(catalog, b) + "（请取消其中一个再安装）");
                    }
                }
            }

            return result;
        }

        private static int CompareCategories(PluginCategory a, PluginCategory b)
        {
            int oa = a != null ? a.order : 0;
            int ob = b != null ? b.order : 0;
            return oa.CompareTo(ob);
        }
    }

    internal sealed class OpenAppFilterLocalPlan
    {
        public string KernelVersion { get; set; }
        public string TargetSlug { get; set; }
        public string PackageManager { get; set; }
        public string TargetArchivePath { get; set; }
        public string TargetArchiveSha256 { get; set; }
        public string LuciPkgPath { get; set; }
        public string LuciPkgSha256 { get; set; }
        public string ZhPkgPath { get; set; }
        public string ZhPkgSha256 { get; set; }
        public string ErrorMessage { get; set; }
        public List<string> Warnings { get; private set; }

        public bool IsValid { get { return string.IsNullOrEmpty(ErrorMessage) && !string.IsNullOrEmpty(TargetArchivePath); } }

        public OpenAppFilterLocalPlan()
        {
            Warnings = new List<string>();
        }

        public List<string> AllFiles()
        {
            var files = new List<string>();
            if (!string.IsNullOrEmpty(TargetArchivePath)) files.Add(TargetArchivePath);
            if (!string.IsNullOrEmpty(LuciPkgPath)) files.Add(LuciPkgPath);
            if (!string.IsNullOrEmpty(ZhPkgPath)) files.Add(ZhPkgPath);
            return files;
        }
    }

    internal static class OpenAppFilterHelper
    {
        private static readonly Regex SafeKernelRegex = new Regex("^[A-Za-z0-9._+-]{1,64}$");

        public static bool IsSafeKernelVersion(string kernelVersion)
        {
            if (string.IsNullOrEmpty(kernelVersion)) return false;
            return SafeKernelRegex.IsMatch(kernelVersion);
        }

        private static string ShellSingleQuote(string value)
        {
            return "'" + (value ?? "").Replace("'", "'\"'\"'") + "'";
        }

        public static string FormatTargetSlug(string distribTarget)
        {
            if (string.IsNullOrEmpty(distribTarget)) return "";
            return distribTarget.Trim().Replace('/', '_').Replace('-', '_').ToLowerInvariant();
        }

        public static OpenAppFilterLocalPlan BuildLocalPlan(
            string folderPath,
            string distribTarget,
            string kernelVersion,
            string pkgMgr)
        {
            var plan = new OpenAppFilterLocalPlan();
            plan.TargetSlug = FormatTargetSlug(distribTarget);
            plan.KernelVersion = (kernelVersion ?? "").Trim();
            plan.PackageManager = string.Equals(pkgMgr, "opkg", StringComparison.OrdinalIgnoreCase) ? "opkg" : "apk";

            if (string.IsNullOrEmpty(folderPath) || !Directory.Exists(folderPath))
            {
                plan.ErrorMessage = "本地 OAF 离线包目录不存在。";
                return plan;
            }
            if (plan.TargetSlug.Length == 0 || plan.KernelVersion.Length == 0)
            {
                plan.ErrorMessage = "请填写完整的目标架构（如 x86/64、mediatek/filogic）与内核版本（uname -r）。";
                return plan;
            }
            if (!IsSafeKernelVersion(plan.KernelVersion))
            {
                plan.ErrorMessage = "内核版本格式不合法（仅允许字母、数字、点、加号、下划线和连字符）。";
                return plan;
            }

            string pkgExt = plan.PackageManager == "apk" ? ".apk" : ".ipk";
            string[] all = Directory.GetFiles(folderPath, "*", SearchOption.TopDirectoryOnly);
            Array.Sort(all, StringComparer.OrdinalIgnoreCase);
            string lowerTarget = plan.TargetSlug.ToLowerInvariant();
            string lowerKernel = plan.KernelVersion.ToLowerInvariant();
            int archiveMatches = 0;

            for (int i = 0; i < all.Length; i++)
            {
                string file = all[i];
                string name = Path.GetFileName(file).ToLowerInvariant();
                if (name.EndsWith(".tar.gz") && name.Contains(lowerTarget) && name.Contains(lowerKernel))
                {
                    archiveMatches++;
                    if (plan.TargetArchivePath == null)
                    {
                        plan.TargetArchivePath = file;
                    }
                }
                else if (plan.LuciPkgPath == null && name.StartsWith("luci-app-oaf") && name.EndsWith(pkgExt))
                {
                    plan.LuciPkgPath = file;
                }
                else if (plan.ZhPkgPath == null && name.StartsWith("luci-i18n-oaf-zh-cn") && name.EndsWith(pkgExt))
                {
                    plan.ZhPkgPath = file;
                }
            }

            if (string.IsNullOrEmpty(plan.TargetArchivePath))
            {
                plan.ErrorMessage = "目录中未找到同时匹配架构「" + plan.TargetSlug + "」和内核「" + plan.KernelVersion + "」的 .tar.gz 离线包。";
                return plan;
            }
            if (archiveMatches > 1)
            {
                plan.ErrorMessage = "目录中存在 " + archiveMatches + " 个同时匹配架构「" + plan.TargetSlug + "」和内核「" + plan.KernelVersion + "」的压缩包，请只保留一个后再推送。";
                return plan;
            }
            plan.TargetArchiveSha256 = ComputeSha256(plan.TargetArchivePath);
            if (!string.IsNullOrEmpty(plan.LuciPkgPath)) plan.LuciPkgSha256 = ComputeSha256(plan.LuciPkgPath);
            if (!string.IsNullOrEmpty(plan.ZhPkgPath)) plan.ZhPkgSha256 = ComputeSha256(plan.ZhPkgPath);
            if (string.IsNullOrEmpty(plan.LuciPkgPath))
            {
                plan.Warnings.Add("未找到独立的 luci-app-oaf" + pkgExt + "，远端将尝试使用压缩包内自带的 LuCI 包。");
            }
            return plan;
        }

        private static bool IsSafeRemoteFileName(string name)
        {
            return !string.IsNullOrEmpty(name) && Regex.IsMatch(name, @"\A[A-Za-z0-9._+-]{1,128}\z") && !name.Contains("..");
        }

        private static bool IsSafeCmdLocalPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            return path.IndexOfAny(new char[] { '"', '%', '!', '&', '|', '<', '>', '^', '\r', '\n' }) < 0;
        }

        private static List<KeyValuePair<string, string>> CollectPlanFileHashes(OpenAppFilterLocalPlan plan)
        {
            var pairs = new List<KeyValuePair<string, string>>();
            if (!string.IsNullOrEmpty(plan.TargetArchivePath) && !string.IsNullOrEmpty(plan.TargetArchiveSha256))
                pairs.Add(new KeyValuePair<string, string>(plan.TargetArchivePath, plan.TargetArchiveSha256.ToLowerInvariant()));
            if (!string.IsNullOrEmpty(plan.LuciPkgPath) && !string.IsNullOrEmpty(plan.LuciPkgSha256))
                pairs.Add(new KeyValuePair<string, string>(plan.LuciPkgPath, plan.LuciPkgSha256.ToLowerInvariant()));
            if (!string.IsNullOrEmpty(plan.ZhPkgPath) && !string.IsNullOrEmpty(plan.ZhPkgSha256))
                pairs.Add(new KeyValuePair<string, string>(plan.ZhPkgPath, plan.ZhPkgSha256.ToLowerInvariant()));
            return pairs;
        }

        private static string BuildRemoteMetaCmd(OpenAppFilterLocalPlan plan, List<KeyValuePair<string, string>> pairs)
        {
            var metaCmdSb = new StringBuilder();
            metaCmdSb.Append("rm -rf /tmp/rfi_oaf && mkdir -p /tmp/rfi_oaf && printf 'KERNEL=%s\\n' ")
                .Append(ShellSingleQuote(plan.KernelVersion))
                .Append(" > /tmp/rfi_oaf/meta.txt && : > /tmp/rfi_oaf/sha256sums.txt");
            for (int i = 0; i < pairs.Count; i++)
            {
                string fn = Path.GetFileName(pairs[i].Key);
                if (!IsSafeRemoteFileName(fn) || !IsSafeCmdLocalPath(pairs[i].Key))
                    throw new InvalidOperationException("离线包文件名或路径包含不安全字符：" + fn);
                metaCmdSb.Append(" && printf '%s  %s\\n' ")
                    .Append(ShellSingleQuote(pairs[i].Value))
                    .Append(" ")
                    .Append(ShellSingleQuote(fn))
                    .Append(" >> /tmp/rfi_oaf/sha256sums.txt");
            }
            return metaCmdSb.ToString();
        }

        private static void ValidateSshTarget(OpenAppFilterLocalPlan plan, string host, int port, string user)
        {
            if (plan == null || !plan.IsValid || !IsSafeKernelVersion(plan.KernelVersion))
                throw new InvalidOperationException("OAF 离线包校验方案无效或内核版本不合法。");
            if (string.IsNullOrEmpty(host) || host.StartsWith("-") || !Regex.IsMatch(host, @"\A[A-Za-z0-9.:\[\]-]+\z"))
                throw new ArgumentException("无效的 SSH 主机地址。");
            if (string.IsNullOrEmpty(user) || user.StartsWith("-") || !Regex.IsMatch(user, @"\A[A-Za-z0-9._-]+\z"))
                throw new ArgumentException("无效的 SSH 用户名。");
            if (port < 1 || port > 65535)
                throw new ArgumentException("无效的 SSH 端口。");
        }

        public static string BuildScpAndInstallCommand(OpenAppFilterLocalPlan plan, string host, int port, string user, string remoteInstallCmd)
        {
            ValidateSshTarget(plan, host, port, user);
            var pairs = CollectPlanFileHashes(plan);
            string metaCmd = BuildRemoteMetaCmd(plan, pairs);

            var sb = new StringBuilder();
            sb.Append("ssh -p ").Append(port).Append(" -- ").Append(user).Append("@").Append(host)
                .Append(" \"").Append(metaCmd.Replace("\"", "\\\"")).Append("\"");
            for (int i = 0; i < pairs.Count; i++)
            {
                sb.Append(" && scp -P ").Append(port).Append(" -- \"").Append(pairs[i].Key).Append("\" ")
                    .Append(user).Append("@").Append(host).Append(":/tmp/rfi_oaf/");
            }
            string verifyAndRun = "cd /tmp/rfi_oaf && sha256sum -c sha256sums.txt && " + remoteInstallCmd;
            sb.Append(" && ssh -t -p ").Append(port).Append(" -- ").Append(user).Append("@").Append(host)
                .Append(" \"").Append(verifyAndRun.Replace("\"", "\\\"")).Append("\"");
            return sb.ToString();
        }

        public static string BuildOafTempCmdScript(OpenAppFilterLocalPlan plan, string sshExe, string scpExe, string host, int port, string user, string remoteInstallCmd)
        {
            ValidateSshTarget(plan, host, port, user);
            var pairs = CollectPlanFileHashes(plan);
            string metaCmd = BuildRemoteMetaCmd(plan, pairs);

            var cmd = new StringBuilder();
            cmd.Append("@echo off\r\n");
            cmd.Append("chcp 65001 >nul\r\n");
            cmd.Append("echo [OAF] 正在创建远端目录并写入校验清单...\r\n");
            cmd.Append("\"").Append(sshExe).Append("\" -p ").Append(port).Append(" -- ").Append(user).Append("@").Append(host)
                .Append(" \"").Append(metaCmd.Replace("\"", "\\\"")).Append("\" || exit /b %errorlevel%\r\n");
            for (int i = 0; i < pairs.Count; i++)
            {
                cmd.Append("echo [OAF] 正在上传 ").Append(Path.GetFileName(pairs[i].Key)).Append("...\r\n");
                cmd.Append("\"").Append(scpExe).Append("\" -P ").Append(port).Append(" -- \"").Append(pairs[i].Key).Append("\" ")
                    .Append(user).Append("@").Append(host).Append(":/tmp/rfi_oaf/ || exit /b %errorlevel%\r\n");
            }
            string verifyAndRun = "cd /tmp/rfi_oaf && sha256sum -c sha256sums.txt && " + remoteInstallCmd;
            cmd.Append("echo [OAF] 校验通过，正在启动远端安装...\r\n");
            cmd.Append("\"").Append(sshExe).Append("\" -t -p ").Append(port).Append(" -- ").Append(user).Append("@").Append(host)
                .Append(" \"").Append(verifyAndRun.Replace("\"", "\\\"")).Append("\"\r\n");
            cmd.Append("exit /b %errorlevel%\r\n");
            return cmd.ToString();
        }

        public static string ComputeSha256(string path)
        {
            using (var sha = SHA256.Create())
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                byte[] hash = sha.ComputeHash(fs);
                var sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                    sb.Append(hash[i].ToString("X2"));
                return sb.ToString();
            }
        }
    }
}
