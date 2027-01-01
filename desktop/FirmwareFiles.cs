using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace RouterFirmwareInstaller
{
    internal sealed class FirmwareFiles : IDisposable
    {
        private static readonly Dictionary<string, string[]> TrustedRedirectHostsByOrigin =
            new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                { "downloads.openwrt.org", new[] { "downloads.openwrt.org", "mirror-03.infra.openwrt.org" } },
                { "downloads.immortalwrt.org", new[] { "downloads.immortalwrt.org" } },
                { "fw.koolcenter.com", new[] { "fw.koolcenter.com" } },
                { "download.ttcoder.cn", new[] { "download.ttcoder.cn" } }
            };

        private static bool IsAllowedRedirectHost(string originHost, string nextHost)
        {
            if (String.Equals(nextHost, originHost, StringComparison.OrdinalIgnoreCase)) return true;
            string[] allowed;
            if (TrustedRedirectHostsByOrigin.TryGetValue(originHost, out allowed))
            {
                for (int i = 0; i < allowed.Length; i++)
                    if (String.Equals(allowed[i], nextHost, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private readonly string directory;
        internal string CacheDirectory { get { return directory; } }
        private readonly HttpClient client;

        public FirmwareFiles()
        {
            directory = Path.Combine(Path.GetTempPath(), "RouterFirmware-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("RouterFirmwareInstaller/0.1");
        }

        public async Task<string> PrepareAsync(FirmwareSource source, FirmwareDevice device, FirmwareImage image,
            string localFile, IProgress<int> progress, CancellationToken cancellation)
        {
            Uri url = source.ImageUri(device, image);
            string output = Path.Combine(directory, image.name);
            if (localFile == null && File.Exists(output) && image.HasTrustedPublisherDigest)
            {
                if (String.Equals(await Task.Run(() => HashFile(output), cancellation), image.sha256, StringComparison.OrdinalIgnoreCase))
                {
                    progress.Report(100);
                    return output;
                }
                TryDeleteFile(output);
            }
            foreach (string stale in Directory.GetFiles(directory, "*.part"))
            {
                TryDeleteFile(stale);
            }
            string partial = output + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".part";
            try
            {
                if (localFile == null)
                {
                    using (var response = await GetWithSafeRedirectsAsync(url, cancellation))
                    {
                        response.EnsureSuccessStatusCode();
                        using (var stream = await response.Content.ReadAsStreamAsync())
                            await CopyVerifiedAsync(stream, response.Content.Headers.ContentLength, partial, image, progress, cancellation);
                    }
                }
                else
                {
                    using (var input = new FileStream(localFile, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 128, true))
                        await CopyVerifiedAsync(input, input.Length, partial, image, progress, cancellation);
                }
                cancellation.ThrowIfCancellationRequested();
                if (File.Exists(output)) File.Replace(partial, output, null);
                else File.Move(partial, output);
                progress.Report(100);
                return output;
            }
            finally
            {
                TryDeleteFile(partial);
            }
        }

        private async Task<HttpResponseMessage> GetWithSafeRedirectsAsync(Uri initialUrl, CancellationToken cancellation)
        {
            Uri current = initialUrl;
            string originHost = initialUrl.Host;
            for (int hop = 0; hop <= 5; hop++)
            {
                HttpResponseMessage response;
                using (var headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                {
                    headerTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                    try { response = await client.GetAsync(current, HttpCompletionOption.ResponseHeadersRead, headerTimeout.Token); }
                    catch (OperationCanceledException)
                    {
                        if (cancellation.IsCancellationRequested) throw;
                        throw new TimeoutException("连接服务器或读取响应头超过 30 秒，请检查网络后重试。");
                    }
                }
                int code = (int)response.StatusCode;
                if (code == 301 || code == 302 || code == 303 || code == 307 || code == 308)
                {
                    Uri location = response.Headers.Location;
                    response.Dispose();
                    if (location == null) throw new InvalidDataException("下载服务器返回了无效的重定向地址。");
                    Uri next = location.IsAbsoluteUri ? location : new Uri(current, location);
                    if (next.Scheme != Uri.UriSchemeHttps || !next.IsDefaultPort ||
                        !String.IsNullOrEmpty(next.UserInfo) || !String.IsNullOrEmpty(next.Fragment))
                        throw new InvalidDataException("拒绝不安全的重定向地址（仅允许 HTTPS）。");
                    if (!IsAllowedRedirectHost(originHost, next.Host))
                        throw new InvalidDataException("拒绝跳转到未授权的下载域名：" + next.Host);
                    current = next;
                    continue;
                }
                return response;
            }
            throw new InvalidDataException("下载重定向次数超过限制（最多 5 次）。");
        }

        private static async Task CopyVerifiedAsync(Stream input, long? length, string partial, FirmwareImage image,
            IProgress<int> progress, CancellationToken cancellation)
        {
            const long maxBytes = 2L * 1024 * 1024 * 1024;
            if (length.HasValue && (length.Value <= 0 || length.Value > maxBytes || (image.size > 0 && length.Value != image.size)))
                throw new InvalidDataException("文件长度与所选镜像不符。");
            var buffer = new byte[1024 * 128];
            long written = 0;
            int reported = -1;
            using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, buffer.Length, true))
            using (var sha = SHA256.Create())
            {
                int count;
                while (true)
                {
                    using (var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                    {
                        idle.CancelAfter(TimeSpan.FromSeconds(30));
                        try { count = await input.ReadAsync(buffer, 0, buffer.Length, idle.Token); }
                        catch (OperationCanceledException)
                        {
                            if (cancellation.IsCancellationRequested) throw;
                            throw new TimeoutException("下载停顿超过 30 秒，请检查网络后重试。");
                        }
                    }
                    if (count <= 0) break;
                    written += count;
                    if (written > maxBytes || (length.HasValue && written > length.Value) || (image.size > 0 && written > image.size))
                        throw new InvalidDataException("下载或读取的数据超过镜像大小。");
                    await file.WriteAsync(buffer, 0, count, cancellation);
                    sha.TransformBlock(buffer, 0, count, null, 0);
                    if (length > 0)
                    {
                        int percentage = (int)Math.Min(99, written * 100 / length.Value);
                        if (percentage != reported) { progress.Report(percentage); reported = percentage; }
                    }
                }
                sha.TransformFinalBlock(new byte[0], 0, 0);
                if (written == 0 || (length.HasValue && written != length.Value) || (image.size > 0 && written != image.size) ||
                    (image.HasTrustedPublisherDigest && !String.Equals(ToHex(sha.Hash), image.sha256, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("SHA-256 校验失败，文件与所选官方镜像不符。");
            }
        }

        public async Task<StagedImage> PrepareFirstBootAsync(string imagePath, FirmwareImage firmware,
            FirstBootSettings settings, CancellationToken cancellation)
        {
            string path = Path.Combine(directory, "router-firstboot-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".img");
            try
            {
                string digest = await Task.Run(() =>
                {
                    using (var input = File.OpenRead(imagePath))
                        return FirstBootImage.Create(input, firmware, path, settings, cancellation);
                }, cancellation);
                return new StagedImage(path, digest, true);
            }
            catch
            {
                TryDeleteFile(path);
                throw;
            }
        }

        public Task<StagedImage> PrepareRawAsync(string imagePath, string digest, long capacity, CancellationToken cancellation)
        {
            return Task.Run(() =>
            {
                if (imagePath.EndsWith(".img", StringComparison.OrdinalIgnoreCase))
                {
                    RawMedia.CheckLength(new FileInfo(imagePath).Length, capacity);
                    string effectiveDigest = digest;
                    if (!String.IsNullOrEmpty(effectiveDigest))
                    {
                        using (var rawInput = File.OpenRead(imagePath))
                            RawMedia.CheckImage(rawInput, effectiveDigest);
                    }
                    else
                    {
                        effectiveDigest = HashFile(imagePath);
                    }
                    return new StagedImage(imagePath, effectiveDigest, false);
                }
                string path = Path.Combine(directory, "router-raw-" + Guid.NewGuid().ToString("N") + ".img");
                try
                {
                    using (var input = File.OpenRead(imagePath))
                    {
                        if (!String.IsNullOrEmpty(digest))
                            RawMedia.CheckImage(input, digest);
                        input.Position = 0;
                        using (var gzip = new GZipStream(input, CompressionMode.Decompress))
                        using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        using (var sha = SHA256.Create())
                        {
                            var buffer = new byte[RawMedia.BufferSize];
                            long length = 0;
                            int count;
                            while ((count = gzip.Read(buffer, 0, buffer.Length)) != 0)
                            {
                                cancellation.ThrowIfCancellationRequested();
                                length += count;
                                if (length > capacity) throw new IOException("目标介质容量小于解压后的镜像。");
                                if (length > RawMedia.MaxSize) throw new InvalidDataException("解压后的镜像超过大小上限。");
                                output.Write(buffer, 0, count);
                                sha.TransformBlock(buffer, 0, count, null, 0);
                            }
                            RawMedia.CheckLength(length, capacity);
                            sha.TransformFinalBlock(new byte[0], 0, 0);
                            return new StagedImage(path, ToHex(sha.Hash), true);
                        }
                    }
                }
                catch
                {
                    TryDeleteFile(path);
                    throw;
                }
            }, cancellation);
        }

        private static void TryDeleteFile(string path)
        {
            if (String.IsNullOrEmpty(path)) return;
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        internal static string HashFile(string path)
        {
            using (var file = File.OpenRead(path))
            using (var sha = SHA256.Create()) return ToHex(sha.ComputeHash(file));
        }

        private static string ToHex(byte[] bytes) { return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant(); }

        public void Dispose()
        {
            client.Dispose();
            try
            {
                foreach (string path in Directory.GetFiles(directory)) File.Delete(path);
                Directory.Delete(directory);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal sealed class StagedImage : IDisposable
    {
        internal string Path { get; private set; }
        internal string Digest { get; private set; }

        private readonly bool temporary;

        internal StagedImage(string path, string digest, bool temporary) { Path = path; Digest = digest; this.temporary = temporary; }

        public void Dispose()
        {
            if (!temporary) return;
            try { File.Delete(Path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
