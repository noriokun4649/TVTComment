using Sgml;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace Nichan
{
    sealed class ArchivedThreadListRetriever
    {
        private const string AggregateHost = "kako.5ch.io";
        private const string DailyIndexQueryPrefix = "?date=";
        private const int MaxPagesPerDay = 128;
        private const int ThreadsPerDailyPage = 100;

        public string Board => board.AbsolutePath.Trim('/');
        public bool IsPrepared => root != null;
        private readonly Uri board;
        private readonly HttpClient client;
        private readonly MirrorArchiveIndex mirror;
        private Page root;
        private readonly Dictionary<string, (Page Page, DateTime Expires)> cache = new Dictionary<string, (Page, DateTime)>();
        internal sealed class Page
        {
            public Uri Uri;
            public List<Thread> Threads = new List<Thread>();
            public List<(Uri Uri, long Start, long End)> Ranges = new List<(Uri, long, long)>();
            public List<Uri> Servers = new List<Uri>();
            public int LastPage = 1;
            public DailyIndexForm DateForm;
            public long? OlderCursor;
            public bool UsedForWideSearch;
        }
        public ArchivedThreadListRetriever(string board, string server) : this(new Uri($"https://{server}.5ch.io/{board}/"))
        {
        }

        public ArchivedThreadListRetriever(Uri board, HttpClient client = null)
        {
            this.board = ThreadAddress.NormalizeBoard(board);
            this.client = client ?? sharedClient;
            mirror = new MirrorArchiveIndex(this.board, this.client);
        }

        private static readonly HttpClient sharedClient = BoardClient.CreateHttpClient(decompress: true);

        public async Task Prepare(CancellationToken token)
        {
            root = await GetPageAsync(new Uri(board, "kako/"), token).ConfigureAwait(false);
        }

        internal static Page ParsePage(string html, Uri finalUri)
        {
            using var reader = new StringReader(html);
            using var sgml = new SgmlReader { DocType = "HTML", IgnoreDtd = true, CaseFolding = CaseFolding.ToLower, InputStream = reader };
            var document = XDocument.Load(sgml);
            var page = new Page { Uri = finalUri, DateForm = DailyIndexForm.FindIn(document, finalUri) };
            var legacyIndex = new Uri(finalUri, "kako-legacy.html");
            var byId = new Dictionary<string, Thread>();
            foreach (var row in document.Descendants().Where(e => HasClass(e, "main_odd") || HasClass(e, "main_even")))
            {
                var link = row.Descendants().FirstOrDefault(x => HasClass(x, "title"))?.Descendants("a").FirstOrDefault();
                var href = (string)link?.Attribute("href");
                if (href == null || !ThreadAddress.TryParse(new Uri(finalUri, href).AbsoluteUri, out var address))
                    continue;
                int.TryParse(row.Descendants().FirstOrDefault(x => HasClass(x, "lines"))?.Value.Trim(), out int count);
                byId[address.Identity] = new Thread
                {
                    Uri = address.ThreadUri,
                    Name = address.ThreadId,
                    Title = link.Value.Trim(),
                    ResCount = count
                };
            }
            // 旧サーバー集約サイトのサーバー描画済み一覧にも対応
            foreach (var link in document.Descendants("a"))
            {
                var href = (string)link.Attribute("href");
                if (href == null || !Uri.TryCreate(finalUri, href, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
                    continue;
                uri = ThreadAddress.Normalize(uri);
                if (ThreadAddress.TryParse(uri.AbsoluteUri, out var address))
                {
                    if (!byId.ContainsKey(address.Identity))
                        byId[address.Identity] = new Thread
                        {
                            Uri = address.ThreadUri,
                            Name = address.ThreadId,
                            Title = link.Value.Trim()
                        };
                    continue;
                }
                var range = Regex.Match(link.Value, @"(?<first>\d{9,12})\s*-\s*(?<last>\d{9,12})");
                if (range.Success && uri.AbsolutePath.Contains("/kako/", StringComparison.Ordinal))
                {
                    long a = long.Parse(range.Groups["first"].Value), b = long.Parse(range.Groups["last"].Value);
                    page.Ranges.Add((uri, Math.Min(a, b), Math.Max(a, b)));
                }
                else if (HasClass(link.Parent, "menu_link") && ThreadAddress.Is5chHost(uri.Host) && (uri.Host != finalUri.Host || uri == legacyIndex))
                    page.Servers.Add(uri);
                var pagination = Regex.Match(uri.Query, @"(?:\?|&)page=(\d+)(?:&|$)");
                if (uri.Host == finalUri.Host && pagination.Success && int.TryParse(pagination.Groups[1].Value, out var number))
                    page.LastPage = Math.Max(page.LastPage, number);
            }
            page.Threads = byId.Values.ToList();
            page.OlderCursor = FindOlderCursor(page, document);
            return page;
        }
        private static bool HasClass(XElement element, string name) => ((string)element?.Attribute("class") ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Contains(name);

        internal sealed class DailyIndexForm(Uri actionUri, DateOnly firstAvailableDate, DateOnly lastAvailableDate)
        {
            private const string DateFormat = "yyyy-MM-dd";
            private const int MaxDaysPerSearch = 31;

            public static DailyIndexForm FindIn(XDocument document, Uri pageUri)
            {
                if (pageUri.Host != AggregateHost)
                    return null;

                var form = document.Descendants("form").FirstOrDefault(element => HasClass(element, "date-jump"));
                if (form == null || !Uri.TryCreate(pageUri, (string)form.Attribute("action"), out var action))
                    return null;

                string formAddress = action.GetLeftPart(UriPartial.Path).TrimEnd('/');
                string pageAddress = pageUri.GetLeftPart(UriPartial.Path).TrimEnd('/');
                if (formAddress != pageAddress)
                    return null;

                var dateInput = form.Descendants("input").FirstOrDefault(input =>
                    (string)input.Attribute("type") == "date" && (string)input.Attribute("name") == "date");
                if (!TryReadDate(dateInput, "min", out var firstDate) || !TryReadDate(dateInput, "max", out var lastDate))
                    return null;

                return new DailyIndexForm(action, firstDate, lastDate);
            }

            private static bool TryReadDate(XElement input, string attributeName, out DateOnly date) =>
                DateOnly.TryParseExact((string)input?.Attribute(attributeName), DateFormat,
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

            public IEnumerable<(Uri FirstPage, long Before)> GetFirstPages(DateTimeOffset startTime, DateTimeOffset endTime, long pageEnd)
            {
                var japanOffset = TimeSpan.FromHours(9);
                var startDate = DateOnly.FromDateTime(startTime.ToOffset(japanOffset).DateTime);
                var endDate = DateOnly.FromDateTime(endTime.ToOffset(japanOffset).DateTime);
                int firstDay = Math.Max(startDate.DayNumber, firstAvailableDate.DayNumber);
                int lastDay = Math.Min(endDate.DayNumber, lastAvailableDate.DayNumber);
                if (lastDay - firstDay + 1 > MaxDaysPerSearch)
                    throw new InvalidDataException("日別の過去ログ一覧の検索日数が多すぎます。検索範囲を短くしてください。");

                for (int day = firstDay; day <= lastDay; day++)
                {
                    var date = DateOnly.FromDayNumber(day);
                    var dayUri = new Uri(actionUri, DailyIndexQueryPrefix + date.ToString(DateFormat, CultureInfo.InvariantCulture));
                    long lastSecond = new DateTimeOffset(date.ToDateTime(TimeOnly.MaxValue), japanOffset).ToUnixTimeSeconds();
                    // 翌日0時の before は404になるため、当日最終秒まで含める場合は日付のみの指定
                    if (pageEnd >= lastSecond)
                        yield return (dayUri, lastSecond + 1);
                    else
                        yield return (PageBefore(dayUri, pageEnd + 1), pageEnd + 1);
                }
            }
        }

        private static Uri PageBefore(Uri dayUri, long before) =>
            new Uri(dayUri, dayUri.Query.Split('&', 2)[0] + "&before=" + before.ToString(CultureInfo.InvariantCulture));

        private static long? FindOlderCursor(Page page, XDocument document)
        {
            if (page.Uri.Host != AggregateHost || !page.Uri.Query.StartsWith(DailyIndexQueryPrefix, StringComparison.Ordinal)
                || page.Threads.Count == 0)
                return null;

            long oldest = page.Threads.Min(t => long.Parse(t.Name, CultureInfo.InvariantCulture));
            var olderPage = PageBefore(page.Uri, oldest);
            foreach (var href in document.Descendants("a").Attributes("href"))
            {
                if (href.Value.Contains("&before=", StringComparison.Ordinal)
                    && Uri.TryCreate(page.Uri, href.Value, out var target) && target == olderPage)
                    return oldest;
            }
            return null;
        }

        private async Task<Page> GetPageAsync(Uri uri, CancellationToken token)
        {
            if (cache.TryGetValue(uri.AbsoluteUri, out var cached) && DateTime.UtcNow < cached.Expires)
                return cached.Page;
            using var response = await client.GetAsync(uri, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
            var html = DecodeHtml(bytes, response.Content.Headers.ContentType?.CharSet);
            var page = ParsePage(html, response.RequestMessage?.RequestUri ?? uri);
            if (cache.Count >= 64)
                cache.Remove(cache.Keys.First());
            // kako0001等も先頭ページの増加で内容が移動するため、永久保存しない
            cache[uri.AbsoluteUri] = (page, DateTime.UtcNow.AddMinutes(5));
            return page;
        }
        internal static string DecodeHtml(byte[] bytes, string charset)
        {
            var header = Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 4096));
            bool sjis = (charset ?? header).Contains("shift", StringComparison.OrdinalIgnoreCase) || (charset ?? "").Contains("932");
            return (sjis ? BoardClient.DatEncoding : Encoding.UTF8).GetString(bytes);
        }

        public async Task<IEnumerable<Thread>> GetThreadsCreatedAt(DateTimeOffset startTime, DateTimeOffset endTime, CancellationToken token,
            Action<Thread> onFound = null, HashSet<Uri> failedIndexes = null, Func<Uri, bool> includeIndex = null)
        {
            if (startTime > endTime)
                throw new ArgumentException("検索時刻の範囲が不正です。");
            long start = startTime.ToUnixTimeSeconds(), end = endTime.ToUnixTimeSeconds();
            long minuteEnd = end + (60 - endTime.Second) % 60;
            // スレIDは作成秒のため、127×100秒未満の幅なら日別一覧は128ページ以内。
            // それ以上の幅では上限を守るため、分境界の先読みと、境界の異なる短い検索のページの共用を行わない
            bool wideSearch = minuteEnd - start >= (MaxPagesPerDay - 1) * ThreadsPerDailyPage;
            failedIndexes ??= new HashSet<Uri>();
            DailyIndexForm dateForm = null;

            bool CanRead(Uri uri) => !failedIndexes.Contains(uri) && includeIndex?.Invoke(uri) != false;
            async Task<Page> FetchIndex(Uri uri)
            {
                try
                {
                    return await GetPageAsync(uri, token).ConfigureAwait(false);
                }
                catch (Exception e) when (uri.Host == AggregateHost && !token.IsCancellationRequested
                    && ShouldRecordIndexFailure(uri, e))
                {
                    failedIndexes.Add(uri);
                    return null;
                }
            }
            async Task<Page> ReadIndex(Uri uri)
            {
                if (!CanRead(uri))
                    return null;
                var page = await FetchIndex(uri).ConfigureAwait(false);
                if (IsAggregatePageForBoard(page))
                    dateForm ??= page.DateForm;
                return page;
            }
            async Task<Page> ReadDailyIndex(Uri uri, long before)
            {
                if (!CanRead(uri))
                    return null;
                if (FindCachedDailyPage(uri, before, wideSearch) is Page cachedPage)
                    return cachedPage;
                var page = await FetchIndex(uri).ConfigureAwait(false);
                // 別の板や別の日付へのリダイレクトの除外
                if (!IsAggregatePageForBoard(page) || page.Uri.Query != uri.Query)
                    return null;
                if (wideSearch)
                    page.UsedForWideSearch = true;
                return page;
            }
            // 1日分の日別一覧を before カーソルで遡って読む
            async Task ReadDailyPagesAsync(Uri uri, long before)
            {
                for (int pageNumber = 1; ; pageNumber++)
                {
                    token.ThrowIfCancellationRequested();
                    if (pageNumber > MaxPagesPerDay)
                        throw new InvalidDataException("日別の過去ログ一覧のページ数が多すぎます。検索範囲を短くしてください。");

                    Page page;
                    try
                    {
                        page = await ReadDailyIndex(uri, before).ConfigureAwait(false);
                    }
                    catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound)
                    {
                        return;
                    }
                    if (page == null)
                        return;

                    // 共用したページに含まれる before 以降のスレは前のページで追加済み
                    AddThreadsInRange(page, before - 1);
                    if (page.OlderCursor is not long next || next <= start || next >= before)
                        return;
                    before = next;
                    uri = PageBefore(uri, before);
                }
            }
            // 5chの一覧と並行した、2ch.scの過去ログ倉庫の取得
            var mirrorTask = includeIndex?.Invoke(mirror.IndexUri) != false ? mirror.GetThreadsAsync(start, end, token) : null;
            try
            {
                root = await ReadIndex(new Uri(board, "kako/")).ConfigureAwait(false);
            }
            // 5chの一覧がない板での、2ch.scの過去ログ倉庫だけによる検索
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound && mirrorTask != null)
            {
                root = null;
            }
            var found = new List<Thread>();
            void AddThreadsInRange(Page page, long last)
            {
                last = Math.Min(last, end);
                foreach (var thread in page.Threads)
                {
                    if (!long.TryParse(thread.Name, out long createdAt) || createdAt < start || createdAt > last)
                        continue;

                    found.Add(thread);
                    onFound?.Invoke(thread);
                }
            }
            var pending = new Queue<Page>();
            pending.Enqueue(root);
            var visited = new HashSet<string>();
            while (pending.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                var page = pending.Dequeue();
                if (page == null || !visited.Add(page.Uri.AbsoluteUri))
                    continue;
                if (visited.Count > 128)
                    throw new InvalidDataException("検索対象の過去ログ一覧が多すぎます。検索範囲を短くしてください。");
                AddThreadsInRange(page, end);
                foreach (var range in page.Ranges.Where(r => r.Start <= end && start <= r.End))
                {
                    if (visited.Contains(range.Uri.AbsoluteUri))
                        continue;
                    try
                    {
                        pending.Enqueue(await ReadIndex(range.Uri).ConfigureAwait(false));
                    }
                    catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound)
                    { }
                }
                long oldest = page.Threads.Select(t => long.Parse(t.Name)).DefaultIfEmpty(long.MaxValue).Min();
                long oldestRange = page.Ranges.Select(r => r.Start).DefaultIfEmpty(oldest).Min();
                if (start < Math.Min(oldest, oldestRange))
                {
                    foreach (var server in page.Servers)
                    {
                        try
                        {
                            var other = await ReadIndex(server).ConfigureAwait(false);
                            if (other?.LastPage > 1 && other.Ranges.Count == 0)
                                await GetPagedThreadsAsync(other, start, end, token, ReadIndex, found, onFound).ConfigureAwait(false);
                            else
                                pending.Enqueue(other);
                        }
                        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound || server.Host == page.Uri.Host)
                        { }
                        catch (OperationCanceledException) when (server.Host == page.Uri.Host && !token.IsCancellationRequested)
                        { }
                    }
                }
            }
            // 同一スレが両方の一覧にある場合に板側URLを優先するため、日別一覧は最後に読む
            if (dateForm != null)
            {
                // 連続再生の次の検索とページを共用するため、経過済みの分境界まで取得。返すスレは指定された終了秒まで
                long pageEnd = !wideSearch && minuteEnd < DateTimeOffset.UtcNow.ToUnixTimeSeconds() ? minuteEnd : end;
                foreach (var (firstPage, before) in dateForm.GetFirstPages(startTime, endTime, pageEnd))
                    await ReadDailyPagesAsync(firstPage, before).ConfigureAwait(false);
            }
            // 5chの一覧が更新されていない期間の、2ch.scの過去ログ倉庫による補完。5chの一覧にあるスレは5ch側を優先
            if (mirrorTask != null)
            {
                var known = found.Select(t => ThreadAddress.Parse(t.Uri.AbsoluteUri).Identity).ToHashSet();
                foreach (var thread in await mirrorTask.ConfigureAwait(false))
                {
                    if (!known.Add(ThreadAddress.Parse(thread.Uri.AbsoluteUri).Identity))
                        continue;
                    found.Add(thread);
                    onFound?.Invoke(thread);
                }
            }
            return found.DistinctBy(t => ThreadAddress.Parse(t.Uri.AbsoluteUri).Identity).ToArray();
        }

        private Page FindCachedDailyPage(Uri requested, long before, bool wideSearch)
        {
            string prefix = requested.GetLeftPart(UriPartial.Path) + requested.Query.Split('&', 2)[0] + "&before=";
            var now = DateTime.UtcNow;
            foreach (var (url, (page, expires)) in cache)
            {
                // 同じ日の取得済み区間 [最古のスレID, before) によるページ境界のずれの吸収
                if (expires <= now || (wideSearch && !page.UsedForWideSearch) || page.OlderCursor is not long oldest || oldest >= before)
                    continue;
                if (url != page.Uri.AbsoluteUri || !url.StartsWith(prefix, StringComparison.Ordinal))
                    continue;
                if (long.TryParse(url.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out long cachedBefore)
                    && before <= cachedBefore)
                    return page;
            }
            return null;
        }

        private bool IsAggregatePageForBoard(Page page) =>
            page != null && page.Uri.Host == AggregateHost && page.Uri.AbsolutePath.Trim('/') == Board;

        private static bool ShouldRecordIndexFailure(Uri uri, Exception error) => error switch
        {
            HttpRequestException httpError => httpError.StatusCode != HttpStatusCode.NotFound,
            OperationCanceledException => true,
            UriFormatException or XmlException or SgmlParseException =>
                uri.Query.StartsWith(DailyIndexQueryPrefix, StringComparison.Ordinal),
            _ => false
        };

        // 集約一覧のスレッド番号による補間探索と、偏りの大きい範囲での二分探索
        private async Task GetPagedThreadsAsync(Page first, long start, long end, CancellationToken token,
            Func<Uri, Task<Page>> readIndex, List<Thread> result, Action<Thread> onFound)
        {
            int low = 1, high = first.LastPage;
            Uri PageUri(int index) => new UriBuilder(first.Uri) { Query = "page=" + index }.Uri;
            Task<Page> GetPage(int index) => index == 1 ? Task.FromResult(first) : readIndex(PageUri(index));
            long lowerId = first.Threads.Select(t => long.Parse(t.Name)).DefaultIfEmpty(0).Max();
            long upperId = lowerId;
            if (lowerId >= start)
                high = 1;
            else
            {
                upperId = 0;
                try
                {
                    var last = await GetPage(high).ConfigureAwait(false);
                    if (last == null)
                        return;
                    upperId = last.Threads.Select(t => long.Parse(t.Name)).DefaultIfEmpty(0).Max();
                    if (last.Threads.Count > 0 && upperId < start)
                        return;
                }
                catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound)
                { }
                low = 2;
            }
            int slowSteps = 0;
            while (low < high)
            {
                token.ThrowIfCancellationRequested();
                int width = high - low;
                int middle = slowSteps < 2 && lowerId < upperId
                    ? Math.Clamp(low - 1 + (int)Math.Ceiling((high - low + 1) * ((double)(start - lowerId) / (upperId - lowerId))), low, high - 1)
                    : low + width / 2;
                var page = await GetPage(middle).ConfigureAwait(false);
                if (page == null || page.Threads.Count == 0)
                    return;
                long min = page.Threads.Min(t => long.Parse(t.Name)), max = page.Threads.Max(t => long.Parse(t.Name));
                if (max < start)
                {
                    low = middle + 1;
                    lowerId = max;
                }
                else
                {
                    high = middle;
                    upperId = max;
                    if (min < start)
                    {
                        low = middle;
                        break;
                    }
                }
                slowSteps = high - low <= width / 2 ? 0 : slowSteps + 1;
            }
            for (int index = low; index <= first.LastPage; index++)
            {
                token.ThrowIfCancellationRequested();
                var page = await GetPage(index).ConfigureAwait(false);
                // 一覧内の新しい外れ値による、次ページの取得漏れの防止
                if (page == null || page.Threads.Count == 0 || page.Threads.Min(t => long.Parse(t.Name)) > end)
                    break;
                if (index - low >= 64)
                    throw new InvalidDataException("過去ログの検索範囲が広すぎます。");
                foreach (var thread in page.Threads.Where(t => start <= long.Parse(t.Name) && long.Parse(t.Name) <= end))
                {
                    result.Add(thread);
                    onFound?.Invoke(thread);
                }
            }
        }
    }
}
