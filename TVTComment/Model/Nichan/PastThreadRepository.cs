using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reactive.Disposables;
using System.Threading;
using System.Threading.Tasks;

namespace Nichan
{
    // 時刻範囲判定と表示で同じ本文を共有し、有効日時のないログもキャッシュ
    sealed class PastThreadRepository : IDisposable
    {
        internal const int MaxConcurrentLoads = 6;
        private const string UnavailableError = "取得できない過去ログがあります。";
        private readonly HttpClient client;
        private readonly SemaphoreSlim gate = new SemaphoreSlim(MaxConcurrentLoads);
        // 集約先の本文が応答しない場合も板側に残す取得枠
        private readonly SemaphoreSlim aggregateGate = new SemaphoreSlim(MaxConcurrentLoads - 1);
        private readonly Dictionary<string, (Thread Thread, DateTime Expires, string Error)> cache = new Dictionary<string, (Thread, DateTime, string)>();
        private string lastError;
        public volatile bool AggregateLookupStarted;
        public readonly HashSet<Uri> FailedIndexes = new();
        public bool AggregateIndexUnavailable => FailedIndexes.Count != 0;
        public string LastError
        {
            get
            {
                lock (cache)
                    return lastError;
            }
        }
        public void ResetError()
        {
            AggregateLookupStarted = false;
            FailedIndexes.Clear();
            lock (cache)
                lastError = null;
        }
        private void RecordError(string error)
        {
            lock (cache)
                if (error != null && (lastError == null || error == UnavailableError))
                    lastError = error;
        }
        public PastThreadRepository(string userAgent, HttpMessageHandler handler = null)
        {
            client = BoardClient.CreateHttpClient(handler, decompress: true);
            if (!string.IsNullOrWhiteSpace(userAgent))
            {
                client.DefaultRequestHeaders.UserAgent.Clear();
                client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", userAgent);
            }
        }
        /// <param name="mirrorListed">5chの一覧になく2ch.scの過去ログ倉庫だけで見つかったスレ。5chの過去ログ置き場の次に2ch.scを取得</param>
        public async Task<Thread> GetAsync(string url, CancellationToken token, bool reportErrors = true, bool mirrorListed = false)
        {
            var address = ThreadAddress.Parse(url);
            bool aggregate = address.BoardUri.Host.Equals("kako.5ch.io", StringComparison.OrdinalIgnoreCase);
            // 2ch.scの一覧だけのスレは5chのDATとHTMLもないことが多いため、過去ログ置き場の次に2ch.sc
            bool mirrorFirst = mirrorListed && !aggregate && ThreadAddress.Is5chHost(address.BoardUri.Host);
            // 短縮した取得順での失敗による、5chの通常の取得順の失敗記録の上書きの防止
            var source = address.ThreadUri.AbsoluteUri + (mirrorFirst ? "#mirror" : "");
            // 補助の一覧だけで見つかったスレの取得失敗は、検索結果のエラー表示の対象外
            if (mirrorListed)
                reportErrors = false;
            token.ThrowIfCancellationRequested();
            lock (cache)
                if (cache.TryGetValue(address.Identity, out var available) && DateTime.UtcNow < available.Expires)
                    return available.Thread;
            if (aggregate)
                await aggregateGate.WaitAsync(token).ConfigureAwait(false);
            using var aggregateSlot = aggregate ? Disposable.Create(() => aggregateGate.Release()) : null;
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                lock (cache)
                {
                    var now = DateTime.UtcNow;
                    if ((cache.TryGetValue(address.Identity, out var cached) && now < cached.Expires)
                        || (cache.TryGetValue(source, out cached) && now < cached.Expires))
                    {
                        if (reportErrors)
                            RecordError(cached.Error);
                        return cached.Thread;
                    }
                }
                Thread result = null;
                string error = null;
                bool archived = false;
                var attempts = new List<(Uri Uri, bool Html, bool Archive)>();
                var htmlUri = new Uri(address.ThreadUri.AbsoluteUri.Replace("read.cgi/", "read.cgi/c/"));
                // 集約サーバーでのHTML優先による、存在しないDATへのアクセスの削減
                if (aggregate)
                    attempts.Add((htmlUri, true, true));
                if (ThreadAddress.Is5chHost(address.BoardUri.Host))
                    attempts.Add((address.ArchiveDatUri, false, true));
                if (!mirrorFirst)
                {
                    attempts.Add((address.DatUri, false, false));
                    if (!aggregate)
                        attempts.Add((htmlUri, true, true));
                }
                if (ThreadAddress.Is5chHost(address.BoardUri.Host))
                {
                    string server = address.BoardUri.Host.Split('.')[0];
                    attempts.Add((new Uri($"https://{server}.2ch.sc/{address.Board}/dat/{address.ThreadId}.dat"), false, true));
                }
                foreach (var attempt in attempts)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        using var request = new HttpRequestMessage(HttpMethod.Get, attempt.Uri);
                        if (attempt.Html)
                            request.Headers.TryAddWithoutValidation("Cookie", "READJS=off; 5chClassic=on");
                        using var response = await client.SendAsync(request, token).ConfigureAwait(false);
                        if (response.StatusCode == HttpStatusCode.NotFound || response.StatusCode == HttpStatusCode.Gone || response.StatusCode == HttpStatusCode.Forbidden)
                            continue;
                        response.EnsureSuccessStatusCode();
                        var bytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
                        if (attempt.Html)
                        {
                            using var reader = new StringReader(ArchivedThreadListRetriever.DecodeHtml(bytes, response.Content.Headers.ContentType?.CharSet));
                            result = ThreadParser.ParseFromStream(reader);
                        }
                        else
                        {
                            if (bytes.Length == 0 || bytes[^1] != (byte)'\n')
                                throw new DatParserException("DATが空か途中で終了しています。");
                            var parser = new DatParser();
                            parser.Feed(BoardClient.DatEncoding.GetString(bytes));
                            result = new Thread { Title = parser.ThreadTitle };
                            Res res;
                            while ((res = parser.PopRes()) != null)
                                result.Res.Add(res);
                        }
                        result.Name = address.ThreadId;
                        result.Uri = address.ThreadUri;
                        result.ResCount = result.Res.Count;
                        archived = attempt.Archive;
                        error = null;
                        break;
                    }
                    catch (Exception e) when (e is HttpRequestException || e is NichanException || e is IOException || e is System.Xml.XmlException
                        // 2ch.scの応答の遅れによる、同じ検索の他のスレの取得の中断の防止
                        || (e is OperationCanceledException && !token.IsCancellationRequested && MirrorArchiveIndex.IsMirrorHost(attempt.Uri.Host)))
                    {
                        error = "一部の過去ログを取得できませんでした。";
                    }
                }
                token.ThrowIfCancellationRequested();
                if (result == null)
                    error = UnavailableError;
                lock (cache)
                {
                    // 同一スレの本文の共有と、取得失敗のURL単位の記録
                    if (result == null && cache.TryGetValue(address.Identity, out var available) && DateTime.UtcNow < available.Expires)
                        return available.Thread;
                    if (cache.Count >= 128)
                        cache.Remove(cache.Keys.First());
                    cache[result == null ? source : address.Identity] = (result, DateTime.UtcNow + (result == null ? TimeSpan.FromMinutes(5) : archived ? TimeSpan.FromDays(1) : TimeSpan.FromSeconds(30)), error);
                    // 今回の検索対象のエラー集約と、並列取得の成功による上書きの防止
                    if (reportErrors)
                        RecordError(error);
                }
                return result;
            }
            finally
            {
                gate.Release();
            }
        }
        internal static (DateTimeOffset First, DateTimeOffset Last)? GetTimeRange(Thread thread)
        {
            var times = thread?.Res.Where(r => r.Number <= 1000 && r.Date.HasValue)
                .Select(r => new DateTimeOffset(DateTime.SpecifyKind(r.Date.Value, DateTimeKind.Unspecified), TimeSpan.FromHours(9))).ToArray();
            return times == null || times.Length == 0 ? null : (times.Min(), times.Max());
        }
        public void Dispose() => client.Dispose();
    }
}
