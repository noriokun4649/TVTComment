using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Nichan
{
    // 5chの過去ログ一覧に載らない期間を補う、2ch.scの過去ログ倉庫（スレID上位桁ごとのsubject.txt）
    sealed class MirrorArchiveIndex
    {
        private const string HostSuffix = ".2ch.sc";
        private const long WarehouseSpan = 1_000_000;
        // 1回の検索で読む倉庫の上限（約93日分）
        private const int MaxWarehousesPerSearch = 8;
        private const int MaxCachedWarehouses = 32;
        // 2ch.scの待ちによる、5chの一覧で見つかったスレの表示のTimeoutの上限。取得自体は続ける
        private static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(8);
        private static readonly TimeSpan IndexLifetime = TimeSpan.FromHours(1);
        private static readonly TimeSpan EmptyLifetime = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan RecentWarehouseLifetime = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan SettledWarehouseLifetime = TimeSpan.FromDays(1);
        // 倉庫の期間の終了後も、スレの過去ログ化に伴う追加が続く期間
        private static readonly TimeSpan SettleDelay = TimeSpan.FromDays(60);
        private static readonly TimeSpan FailureBackoff = TimeSpan.FromMinutes(10);
        private static readonly Regex WarehouseLink = new Regex(@"\bo(?<number>[0-9]{3,4})/subject\.txt", RegexOptions.IgnoreCase);
        private static readonly Regex SubjectLine = new Regex(@"^(?<id>[0-9]{9,12})\.dat<>(?<title>.*?)\s*\((?<count>[0-9]+)\)\s*$");

        private readonly Uri board;
        private readonly HttpClient client;
        private readonly object sync = new object();
        private (Uri Uri, HashSet<long> Warehouses, DateTime Expires)? index;
        private Task<(Uri Uri, HashSet<long> Warehouses)> indexLoad;
        private DateTime indexRetryAt = DateTime.MinValue;
        private readonly Dictionary<long, (Thread[] Threads, DateTime Expires)> warehouses = new Dictionary<long, (Thread[], DateTime)>();
        private readonly Dictionary<long, Task<Thread[]>> warehouseLoads = new Dictionary<long, Task<Thread[]>>();
        private readonly Dictionary<long, DateTime> warehouseRetryAt = new Dictionary<long, DateTime>();

        public Uri IndexUri { get; }

        public MirrorArchiveIndex(Uri board, HttpClient client)
        {
            this.board = ThreadAddress.NormalizeBoard(board);
            this.client = client;
            string server = this.board.Host.Split('.')[0];
            IndexUri = new Uri($"https://{server}{HostSuffix}/{this.board.AbsolutePath.Trim('/')}/kako/");
        }

        public static bool IsMirrorHost(string host) => host.EndsWith(HostSuffix, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// 作成時刻（スレID）が範囲内のスレ。URLは5chの板
        /// 取得の失敗や期限切れの場合は取得済みの倉庫だけの結果を返し、例外はキャンセルのみ
        /// </summary>
        public async Task<IReadOnlyList<Thread>> GetThreadsAsync(long start, long end, CancellationToken token)
        {
            var result = new List<Thread>();
            long first = start / WarehouseSpan, last = end / WarehouseSpan;
            if (!ThreadAddress.Is5chHost(board.Host) || last - first + 1 > MaxWarehousesPerSearch)
                return result;
            var deadline = Task.Delay(SearchTimeout, token);
            var indexTask = GetIndex();
            if (indexTask == null || await Task.WhenAny(indexTask, deadline).ConfigureAwait(false) != indexTask)
            {
                token.ThrowIfCancellationRequested();
                return result;
            }
            var (indexUri, available) = await indexTask.ConfigureAwait(false);
            for (long number = first; number <= last; number++)
            {
                token.ThrowIfCancellationRequested();
                if (!available.Contains(number) || GetWarehouse(indexUri, number) is not { } load)
                    continue;
                if (await Task.WhenAny(load, deadline).ConfigureAwait(false) != load)
                    break;
                foreach (var thread in await load.ConfigureAwait(false))
                {
                    long id = long.Parse(thread.Name, CultureInfo.InvariantCulture);
                    if (start <= id && id <= end)
                        result.Add(thread);
                }
            }
            token.ThrowIfCancellationRequested();
            return result;
        }

        // 有効なキャッシュ、取得中のタスク、新しい取得の順。再試行の抑制中は前回の内容か null
        private Task<(Uri Uri, HashSet<long> Warehouses)> GetIndex()
        {
            lock (sync)
            {
                var now = DateTime.UtcNow;
                if (index is { } cached && (now < cached.Expires || now < indexRetryAt))
                    return Task.FromResult((cached.Uri, cached.Warehouses));
                if (indexLoad != null)
                    return indexLoad;
                if (now < indexRetryAt)
                    return null;
                return indexLoad = LoadIndexAsync();
            }
        }

        private Task<Thread[]> GetWarehouse(Uri indexUri, long number)
        {
            lock (sync)
            {
                var now = DateTime.UtcNow;
                bool retrying = warehouseRetryAt.TryGetValue(number, out var retryAt) && now < retryAt;
                if (warehouses.TryGetValue(number, out var cached) && (now < cached.Expires || retrying))
                    return Task.FromResult(cached.Threads);
                if (warehouseLoads.TryGetValue(number, out var load))
                    return load;
                if (retrying)
                    return null;
                return warehouseLoads[number] = LoadWarehouseAsync(indexUri, number);
            }
        }

        // 検索の終了時のキャンセルの影響を受けない取得。HttpClientの時間制限で終了し、例外は返さない
        private async Task<(Uri Uri, HashSet<long> Warehouses)> LoadIndexAsync()
        {
            await Task.Yield();
            try
            {
                using var response = await client.GetAsync(IndexUri).ConfigureAwait(false);
                var final = response.RequestMessage?.RequestUri ?? IndexUri;
                // 倉庫の相対URLの基準とするための、ディレクトリ形式への統一
                if (!final.AbsolutePath.EndsWith('/'))
                    final = new UriBuilder(final) { Path = final.AbsolutePath + "/", Query = "" }.Uri;
                var available = new HashSet<long>();
                // 2ch.scに板がない場合は倉庫なし
                if (response.StatusCode != HttpStatusCode.NotFound)
                {
                    response.EnsureSuccessStatusCode();
                    var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    string html = BoardClient.DatEncoding.GetString(bytes);
                    foreach (Match match in WarehouseLink.Matches(html))
                        available.Add(long.Parse(match.Groups["number"].Value, CultureInfo.InvariantCulture));
                }
                lock (sync)
                    // 書式の変化などによる空の索引の長期保持の防止
                    index = (final, available, DateTime.UtcNow + (available.Count == 0 ? EmptyLifetime : IndexLifetime));
                return (final, available);
            }
            catch (Exception)
            {
                lock (sync)
                {
                    indexRetryAt = DateTime.UtcNow + FailureBackoff;
                    return index is { } stale ? (stale.Uri, stale.Warehouses) : (IndexUri, new HashSet<long>());
                }
            }
            finally
            {
                lock (sync)
                    indexLoad = null;
            }
        }

        private async Task<Thread[]> LoadWarehouseAsync(Uri indexUri, long number)
        {
            await Task.Yield();
            try
            {
                var uri = new Uri(indexUri, $"o{number.ToString(CultureInfo.InvariantCulture)}/subject.txt");
                using var response = await client.GetAsync(uri).ConfigureAwait(false);
                var threads = Array.Empty<Thread>();
                if (response.StatusCode != HttpStatusCode.NotFound)
                {
                    response.EnsureSuccessStatusCode();
                    var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    threads = ParseSubject(BoardClient.DatEncoding.GetString(bytes)).ToArray();
                }
                var now = DateTime.UtcNow;
                var periodEnd = DateTimeOffset.FromUnixTimeSeconds((number + 1) * WarehouseSpan).UtcDateTime;
                var lifetime = threads.Length > 0 && periodEnd + SettleDelay < now ? SettledWarehouseLifetime : RecentWarehouseLifetime;
                lock (sync)
                {
                    if (!warehouses.ContainsKey(number) && warehouses.Count >= MaxCachedWarehouses)
                        warehouses.Remove(warehouses.MinBy(x => x.Value.Expires).Key);
                    warehouses[number] = (threads, now + lifetime);
                    warehouseRetryAt.Remove(number);
                }
                return threads;
            }
            // 失敗した倉庫だけの除外と、その倉庫の一定時間の再試行の抑制。期限切れの前回の内容があれば使用
            catch (Exception)
            {
                lock (sync)
                {
                    warehouseRetryAt[number] = DateTime.UtcNow + FailureBackoff;
                    return warehouses.TryGetValue(number, out var stale) ? stale.Threads : Array.Empty<Thread>();
                }
            }
            finally
            {
                lock (sync)
                    warehouseLoads.Remove(number);
            }
        }

        // 書式外の行による倉庫全体の欠落を防ぐための、行単位の読み飛ばし
        private IEnumerable<Thread> ParseSubject(string text)
        {
            foreach (var line in text.Split('\n'))
            {
                var match = SubjectLine.Match(line.TrimEnd('\r'));
                if (!match.Success)
                    continue;
                var address = new ThreadAddress(board, match.Groups["id"].Value);
                if (address.IsAnnouncement)
                    continue;
                int.TryParse(match.Groups["count"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int count);
                yield return new Thread
                {
                    Uri = address.ThreadUri,
                    Name = address.ThreadId,
                    Title = WebUtility.HtmlDecode(match.Groups["title"].Value),
                    ResCount = count,
                    FromMirrorIndex = true
                };
            }
        }
    }
}
