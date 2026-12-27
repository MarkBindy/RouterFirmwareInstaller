using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Reflection;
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
        public int EstimatedMinOverlayMb { get; set; }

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
                    selectedIds.Add(item.id);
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
}
