using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace RouterFirmwareInstaller
{
    internal sealed class FirmwareCatalog
    {
        public string generated { get; set; }
        public FirmwareSource openwrt { get; set; }
        public FirmwareSource istore { get; set; }
        public FirmwareSource immortalwrt { get; set; }
        public FirmwareSource fanchmwrt { get; set; }

        public static FirmwareCatalog Load()
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("FirmwareCatalog"))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                var catalog = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 }
                    .Deserialize<FirmwareCatalog>(reader.ReadToEnd());
                if (catalog == null) catalog = new FirmwareCatalog();
                if (catalog.openwrt == null) catalog.openwrt = new FirmwareSource();
                if (catalog.openwrt.devices == null) catalog.openwrt.devices = new FirmwareDevice[0];
                catalog.openwrt.Identify("OpenWrt", "downloads.openwrt.org", "https://firmware-selector.openwrt.org/",
                    "默认后台 192.168.1.1 · 账号 root · 无默认密码 · 多网口通常 eth0=LAN、eth1=WAN（因设备而异）· 建议扩容");
                if (catalog.istore == null) catalog.istore = new FirmwareSource();
                if (catalog.istore.devices == null) catalog.istore.devices = new FirmwareDevice[0];
                catalog.istore.Identify("iStoreOS", "fw.koolcenter.com", null,
                    "默认后台 192.168.100.1 · 账号 root · 密码 password · 多网口默认 eth0=WAN、其余=LAN（单网口=LAN）· 按需扩容");
                if (catalog.immortalwrt == null) catalog.immortalwrt = new FirmwareSource();
                if (catalog.immortalwrt.devices == null) catalog.immortalwrt.devices = new FirmwareDevice[0];
                catalog.immortalwrt.Identify("ImmortalWrt", "downloads.immortalwrt.org", "https://firmware-selector.immortalwrt.org/",
                    "默认后台 192.168.1.1 (immortalwrt.lan) · 账号 root · 无默认密码 · 多网口通常 eth0=LAN、eth1=WAN（因设备而异）· 建议扩容");
                if (catalog.fanchmwrt == null)
                    catalog.fanchmwrt = new FirmwareSource { site = "https://download.ttcoder.cn/", devices = new FirmwareDevice[0] };
                if (catalog.fanchmwrt.devices == null)
                    catalog.fanchmwrt.devices = new FirmwareDevice[0];
                catalog.fanchmwrt.Identify("FanchmWrt", "download.ttcoder.cn", "https://download.ttcoder.cn/",
                    "默认后台 192.168.1.1 · 账号 root · 密码因版本而异（常见无密码或 password）· 多网口通常 eth0=LAN、eth1=WAN（因设备而异）· 按需扩容");
                NormalizeLegacyOfficialDigests(catalog.openwrt, "openwrt-profiles-json");
                NormalizeLegacyOfficialDigests(catalog.istore, "istore-metadata");
                NormalizeLegacyOfficialDigests(catalog.immortalwrt, "immortalwrt-profiles-json");
                return catalog;
            }
        }

        private static void NormalizeLegacyOfficialDigests(FirmwareSource source, string defaultDigestSource)
        {
            if (source == null || source.devices == null) return;
            for (int i = 0; i < source.devices.Length; i++)
            {
                var device = source.devices[i];
                if (device == null || device.images == null) continue;
                for (int j = 0; j < device.images.Length; j++)
                {
                    var img = device.images[j];
                    if (img == null) continue;
                    // Upgrade only legacy official-source records missing metadata while preserving explicit levels.
                    if (String.IsNullOrEmpty(img.verificationLevel) &&
                        !String.IsNullOrEmpty(img.sha256) &&
                        Regex.IsMatch(img.sha256, @"\A[a-f0-9]{64}\z", RegexOptions.IgnoreCase))
                    {
                        img.verificationLevel = "upstream-sha256";
                        if (String.IsNullOrEmpty(img.digestSource))
                            img.digestSource = defaultDigestSource;
                    }
                }
            }
        }
    }

    internal sealed class FirmwareSource
    {
        private static readonly string[] CommonDevices =
            { "generic", "friendlyarm_nanopi-r4s", "friendlyarm_nanopi-r5s", "friendlyarm_nanopi-r6s",
              "friendlyarm_nanopi-r2s", "rpi-5", "rpi-4", "glinet_gl-mt3000", "xiaomi_mi-router-ax3000t" };
        public string @base { get; set; }
        public string version { get; set; }
        public string site { get; set; }
        public FirmwareDevice[] devices { get; set; }
        internal string Name { get; private set; }
        internal string Selector { get; private set; }
        internal string DefaultInfo { get; private set; }
        private string DownloadHost { get; set; }

        internal void Identify(string name, string downloadHost, string selector, string defaultInfo)
        {
            Name = name;
            DownloadHost = downloadHost;
            Selector = selector;
            DefaultInfo = defaultInfo ?? "";
        }

        public IEnumerable<FirmwareDevice> Search(string input)
        {
            var safeDevices = (devices ?? new FirmwareDevice[0]).Where(d => d != null && d.names != null && d.names.Length > 0);
            string query = CatalogText.Compact(input);
            if (Regex.IsMatch(query, "^(n100|n150|n200|n305|j4125|n5105|n6005)$"))
                return safeDevices.Where(device => device.target == "x86/64" && (device.id == "generic" || device.id == "x86_64" || device.id == "x86-64"));
            if (query.Length == 0)
                return safeDevices.OrderBy(CommonRank).ThenBy(device => device.Name);

            string[] terms = (input ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries)
                .Select(CatalogText.Compact).Where(term => term.Length > 0).ToArray();
            return safeDevices.Select(device => new { Device = device, Rank = device.Match(query, terms) })
                .Where(item => item.Rank > 0).OrderByDescending(item => item.Rank)
                .ThenByDescending(item => (item.Device.images ?? new FirmwareImage[0]).Length > 0).ThenBy(item => item.Device.Name)
                .Select(item => item.Device);
        }

        private static int CommonRank(FirmwareDevice device)
        {
            if (device.target == "x86/64" && (device.id == "x86-64" || device.id == "x86_64")) return 0;
            if (device.id == "generic" && device.target != "x86/64") return CommonDevices.Length;
            int rank = Array.IndexOf(CommonDevices, device.id);
            return rank < 0 ? CommonDevices.Length : rank;
        }

        public Uri ImageUri(FirmwareDevice device, FirmwareImage image)
        {
            if (image == null || String.IsNullOrEmpty(image.name) || !Regex.IsMatch(image.name, @"\A[A-Za-z0-9_.+-]+\z"))
                throw new InvalidDataException("镜像文件名无效。");
            var url = new Uri(image.url ?? @base + (device != null ? device.target : "") + "/" + Uri.EscapeDataString(image.name));
            if (url.Scheme != Uri.UriSchemeHttps || url.Host != DownloadHost ||
                !url.IsDefaultPort || !String.IsNullOrEmpty(url.UserInfo) ||
                !String.IsNullOrEmpty(url.Fragment) || !String.IsNullOrEmpty(url.Query))
                throw new InvalidDataException("该镜像不在受信任的发布目录中。");
            string rawPath = url.AbsolutePath;
            if (rawPath.IndexOf("%2f", StringComparison.OrdinalIgnoreCase) >= 0 ||
                rawPath.IndexOf("%5c", StringComparison.OrdinalIgnoreCase) >= 0 ||
                rawPath.IndexOf('\\') >= 0)
                throw new InvalidDataException("镜像 URL 路径包含非法字符。");
            string[] segments = rawPath.Split('/');
            for (int i = 0; i < segments.Length; i++)
            {
                string seg = Uri.UnescapeDataString(segments[i]);
                if (seg == "." || seg == "..")
                    throw new InvalidDataException("镜像 URL 路径包含非法跳转段。");
            }
            if (!String.IsNullOrEmpty(@base))
            {
                Uri baseUri;
                if (Uri.TryCreate(@base, UriKind.Absolute, out baseUri) &&
                    !url.AbsolutePath.StartsWith(baseUri.AbsolutePath, StringComparison.Ordinal))
                    throw new InvalidDataException("该镜像不在预期的发布目录前缀内。");
            }
            string urlName = Uri.UnescapeDataString(System.IO.Path.GetFileName(url.AbsolutePath));
            if (!String.Equals(urlName, image.name, StringComparison.Ordinal))
                throw new InvalidDataException("镜像 URL 与文件名不一致。");
            return url;
        }
    }

    internal sealed class FirmwareDevice
    {
        private string[] searchNames;
        private string[] searchFields;
        public string id { get; set; }
        public string[] names { get; set; }
        public string[] aliases { get; set; }
        public string[] boards { get; set; }
        public string[] tags { get; set; }
        public string[] variants { get; set; }
        public string target { get; set; }
        public string abi { get; set; }
        public string arch { get; set; }
        public string guide { get; set; }
        public string source { get; set; }
        public Dictionary<string, string> guides { get; set; }
        public string installNote { get; set; }
        public string listedVersion { get; set; }
        public FirmwareImage[] images { get; set; }

        internal string Name { get { return String.Join(" / ", names); } }
        internal bool IsX86 { get { return !String.IsNullOrEmpty(target) && target.StartsWith("x86/", StringComparison.Ordinal); } }

        public override string ToString()
        {
            if (variants != null && variants.Length > 0) return Name + "  ·  " + String.Join(" / ", variants);
            return Name;
        }

        public int Match(string query, string[] terms)
        {
            if (searchFields == null)
            {
                searchNames = new[] { id }.Concat(names).Concat(aliases ?? new string[0])
                    .Concat(boards ?? new string[0]).Select(CatalogText.Compact).ToArray();
                searchFields = searchNames.Concat(new[] { target, abi, arch }.Concat(tags ?? new string[0])
                    .Select(CatalogText.Compact)).ToArray();
            }
            if (searchNames.Contains(query)) return 4;
            if (searchNames.Any(name => name.StartsWith(query, StringComparison.Ordinal))) return 3;
            if (searchFields.Any(value => value.Contains(query))) return 2;
            return terms.All(term => searchFields.Any(value => value.Contains(term))) ? 1 : 0;
        }

        public string Guide(string boot, FirmwareSource selectedSource)
        {
            string bootGuide;
            if (guides != null && guides.TryGetValue(boot ?? "", out bootGuide) && !String.IsNullOrEmpty(bootGuide)) return bootGuide;
            if (!String.IsNullOrEmpty(guide)) return guide;
            if (selectedSource != null && selectedSource.site != null) return source ?? selectedSource.site;
            if (IsX86 && selectedSource != null && selectedSource.Name == "OpenWrt") return "https://openwrt.org/docs/guide-user/installation/openwrt_x86";
            if (selectedSource == null || String.IsNullOrEmpty(selectedSource.Selector)) return "https://openwrt.org/";
            return selectedSource.Selector + "?id=" + Uri.EscapeDataString(id ?? "") +
                "&target=" + Uri.EscapeDataString(target ?? "") + "&version=" + Uri.EscapeDataString(selectedSource.version ?? "");
        }

        public IEnumerable<FirmwareImage> StartupImages(string boot, bool istore)
        {
            var safeImages = (images ?? new FirmwareImage[0]).Where(i => i != null).ToArray();
            if (safeImages.Any(i => !String.IsNullOrEmpty(i.url) && i.url.StartsWith("https://download.ttcoder.cn/", StringComparison.OrdinalIgnoreCase)) && !IsX86)
                return safeImages.Where(i => i.IsDiskImage);
            if (IsX86)
            {
                if (String.IsNullOrEmpty(boot)) return Enumerable.Empty<FirmwareImage>();
                return safeImages.Where(image => image.IsDiskImage &&
                    image.type == (boot == "uefi" ? "combined-efi" : "combined"));
            }

            if (istore)
            {
                bool hasCardProcedure = !String.IsNullOrEmpty(id) && Regex.IsMatch(id, @"\A(r(2s|3s|4s|4s-1g|5s|6s|76s)|rpi[45])\z");
                return hasCardProcedure ? safeImages.Where(image => image.IsDiskImage &&
                    (image.type == "board-image" || image.type == "factory")) : Enumerable.Empty<FirmwareImage>();
            }

            if (String.IsNullOrEmpty(target)) return Enumerable.Empty<FirmwareImage>();
            if (target.StartsWith("bcm27xx/", StringComparison.Ordinal))
                return safeImages.Where(image => image.IsDiskImage && image.type == "factory");
            if (target == "rockchip/armv8" && !String.IsNullOrEmpty(id) && Regex.IsMatch(id, @"\Afriendlyarm_nanopi-r(2s|4s|4s-enterprise|5s|6s)\z"))
                return safeImages.Where(image => image.IsDiskImage && (image.type == "sysupgrade" || image.type == "sdcard"));
            return Enumerable.Empty<FirmwareImage>();
        }
    }

    internal sealed class FirmwareImage
    {
        public string name { get; set; }
        public string sha256 { get; set; }
        public string verificationLevel { get; set; }
        public string digestSource { get; set; }
        public string type { get; set; }
        public string filesystem { get; set; }
        public string url { get; set; }
        public string version { get; set; }
        public long size { get; set; }

        private static readonly string[] TrustedVerificationLevels = { "upstream-sha256", "signed-release" };
        private static readonly string[] TrustedDigestSources =
        {
            "openwrt-profiles-json", "immortalwrt-profiles-json",
            "istore-metadata", "istore-sha256sum",
            "fanchmwrt-files-json", "publisher-signature"
        };

        internal bool HasTrustedPublisherDigest
        {
            get
            {
                if (String.IsNullOrEmpty(sha256) || !Regex.IsMatch(sha256, @"\A[a-f0-9]{64}\z", RegexOptions.IgnoreCase))
                    return false;
                if (String.IsNullOrEmpty(verificationLevel) ||
                    !TrustedVerificationLevels.Contains(verificationLevel, StringComparer.OrdinalIgnoreCase))
                    return false;
                if (String.IsNullOrEmpty(digestSource) ||
                    !TrustedDigestSources.Contains(digestSource, StringComparer.OrdinalIgnoreCase))
                    return false;
                return true;
            }
        }

        internal string EffectiveVerificationLevel
        {
            get
            {
                if (HasTrustedPublisherDigest) return verificationLevel;
                if (!String.IsNullOrEmpty(verificationLevel)) return verificationLevel;
                return "unverified";
            }
        }

        internal bool IsDiskImage
        {
            get { return !String.IsNullOrEmpty(name) &&
                    Regex.IsMatch(name, @"\.img(?:\.gz)?\z", RegexOptions.IgnoreCase) &&
                    (!String.IsNullOrEmpty(sha256) ? Regex.IsMatch(sha256, @"\A[a-f0-9]{64}\z", RegexOptions.IgnoreCase) : !String.IsNullOrEmpty(url)); }
        }

        public override string ToString() { return name; }
    }

    internal static class CatalogText
    {
        public static string Compact(string value)
        {
            if (String.IsNullOrEmpty(value)) return "";
            value = value.Normalize(NormalizationForm.FormKC).ToLowerInvariant()
                .Replace("树莓派", "raspberrypi").Replace("友善电子", "friendlyarm")
                .Replace("friendlyelec", "friendlyarm").Replace("小米", "xiaomi").Replace("红米", "redmi");
            return new string(value.Where(Char.IsLetterOrDigit).ToArray());
        }
    }
}
