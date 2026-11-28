using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Models;
using PdmBridge.Core.Remote;

namespace PdmBridge.Core.Vault
{
    public sealed class StorageReport
    {
        public long TotalUsedBytes { get; set; }
        public long WorkingFilesBytes { get; set; }
        public long VersionArchiveBytes { get; set; }
        public long QuotaBytes { get; set; }
        public double UsagePercent => QuotaBytes > 0 ? (TotalUsedBytes * 100.0) / QuotaBytes : 0;
        public bool IsWarningThresholdExceeded => UsagePercent >= 80.0;
        public Dictionary<string, long> SubteamBytes { get; set; } = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        public List<RemoteItem> LargestFiles { get; set; } = new List<RemoteItem>();
    }

    public sealed class StorageMonitor
    {
        private readonly IRemoteStore _remote;

        public StorageMonitor(IRemoteStore remote)
        {
            _remote = remote ?? throw new ArgumentNullException(nameof(remote));
        }

        public async Task<StorageReport> BuildReportAsync(VaultConfig config, CancellationToken ct)
        {
            var resolver = new VaultPathResolver(config);
            var tree = await _remote.GetCachedTreeAsync(ct).ConfigureAwait(false);
            var files = tree.Where(i => !i.IsFolder && !i.IsTrashed).ToList();

            var report = new StorageReport
            {
                QuotaBytes = config.StorageQuotaBytes
            };

            foreach (var sub in config.Subteams.Keys)
                report.SubteamBytes[sub] = 0;

            foreach (var f in files)
            {
                report.TotalUsedBytes += f.Size;

                if (resolver.IsVersionArchivePath(f.RelativePath))
                    report.VersionArchiveBytes += f.Size;
                else if (!resolver.IsSystemPath(f.RelativePath))
                    report.WorkingFilesBytes += f.Size;

                var match = resolver.MatchSubteam(f.RelativePath);
                if (match.SubteamName != null)
                {
                    report.SubteamBytes.TryGetValue(match.SubteamName, out var prev);
                    report.SubteamBytes[match.SubteamName] = prev + f.Size;
                }
            }

            report.LargestFiles = files
                .Where(f => !resolver.IsSystemPath(f.RelativePath))
                .OrderByDescending(f => f.Size)
                .Take(25)
                .ToList();

            return report;
        }
    }
}
