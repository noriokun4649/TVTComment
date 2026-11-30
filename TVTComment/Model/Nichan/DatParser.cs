// 参考: http://info.5ch.net/index.php/Monazilla/develop/dat

using Sgml;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Web;
using System.Xml;
using System.Xml.Linq;
using System.Xml.XPath;


namespace Nichan
{
    public class DatParserException : NichanException
    {
        public DatParserException() { }
        public DatParserException(string message) : base(message) { }
        public DatParserException(string message, Exception inner) : base(message, inner) { }
    }

    public class DatParser
    {
        public bool FromTheMiddle { get; }
        /// <summary>
        /// 解析結果のスレタイが入る。解析前の場合は<c>null</c>。
        /// </summary>
        public string ThreadTitle { get; private set; }

        public DatParser() : this(false)
        {
        }

        /// <param name="fromTheMiddle">
        /// 真の場合、datデータを最初からでなく中途半端な位置から与えられても解析する。その場合スレタイの解析は行われないしレス番号は正しくない。
        /// </param>
        public DatParser(bool fromTheMiddle)
        {
            FromTheMiddle = fromTheMiddle;
            Reset();
        }

        /// <summary>
        /// DAT文字列を追加し解析する
        /// </summary>
        /// <exception cref="DatParserException"></exception>
        public void Feed(string datString)
        {
            buffer += datString;
            if (buffer == "")
                return;
            var rows = buffer.Split('\n');
            var reses = rows[..^1].Select(x => x.Split("<>")).ToArray();
            buffer = rows[^1];

            bool isFirstLine = isBeforeFirstLine && reses.Length > 0; // 真ならreses[0]は最初の行
            if (isFirstLine)
            {
                isBeforeFirstLine = false;
            }

            if (isFirstLine && FromTheMiddle)
            {
                // 中途半端な位置から始まるデータの場合、最初の行は省く
                reses = reses[1..];
            }

            // 6フィールドでも実害がなさそうなのでエラー出さずに無視する
            // 運営スレが6フィールドになる模様？
            // 通常は5フィールドだが、なぜか先頭行が6フィールドあるdatが確認されている
            if (!reses.All(x => x.Length == 5 || x.Length == 6))
            {
                throw new DatParserException("DATのフィールド数が不正です。");
            }

            if (isFirstLine && !FromTheMiddle)
            {
                // 最初の行からスレタイを取得
                ThreadTitle = HttpUtility.HtmlDecode(reses[0][4].TrimEnd('\r'));
            }

            using var sgmlReader = CreateHtmlReader();

            foreach (var row in reses)
            {
                int startIdx = row[2].IndexOf("ID:");
                string userId = startIdx != -1 ? row[2][(startIdx + 3)..].Split(' ')[0] : null;

                string body = row[3];
                // DAT形式由来の本文両端・改行前後の半角スペース各1文字の除去と、投稿内の字下げの保持
                if (body.Length >= 2 && body[0] == ' ' && body[^1] == ' ')
                    body = body[1..^1].Replace(" <br> ", "<br>");

                using var reader = new StringReader($"<html><div>{body}</div></html>");
                sgmlReader.InputStream = reader;
                XElement text = XDocument.Load(sgmlReader).XPathSelectElement("./html/div");

                this.reses.Enqueue(new Res
                {
                    Number = ++resNum,
                    Name = HttpUtility.HtmlDecode(row[0]),
                    Mail = HttpUtility.HtmlDecode(row[1]),
                    UserId = userId,
                    Date = GetDate(row[2]),
                    Text = text ?? new XElement("div"),
                });
            }
        }

        /// <summary>
        /// 解析結果のレスのキューからレスをポップして返す
        /// </summary>
        public Res PopRes()
        {
            return reses.TryDequeue(out Res res) ? res : null;
        }

        /// <summary>
        /// パーサの状態を初期化する
        /// </summary>
        public void Reset()
        {
            ThreadTitle = null;
            buffer = "";
            reses.Clear();
            resNum = 0;
            isBeforeFirstLine = true;
        }

        private string buffer;
        private readonly Queue<Res> reses = new Queue<Res>();
        private int resNum;
        private bool isBeforeFirstLine;

        // 外部DTDを読み込まずに扱う投稿本文の改行と空白
        private static readonly SgmlDtd commentDtd = SgmlDtd.Parse(null, "HTML",
            new StringReader("<!ELEMENT br - O EMPTY>\n<!ENTITY nbsp '\u00a0'>"), null, null);

        internal static SgmlReader CreateHtmlReader() => new SgmlReader
        {
            DocType = "HTML", IgnoreDtd = true, Dtd = commentDtd,
            WhitespaceHandling = WhitespaceHandling.All, CaseFolding = CaseFolding.ToLower
        };

        private static readonly Regex reDate = new Regex(@"(\d{4})/(\d{1,2})/(\d{1,2})[^ ]* (\d{1,2}):(\d{2}):(\d{2})(?:\.(?<sec>\d+))?");
        internal static DateTime? GetDate(string str)
        {
            Match m = reDate.Match(str);
            if (m.Success) {
                var sec = 0;
                if (m.Groups["sec"].Success)
                {
                    sec = int.Parse((m.Groups["sec"].Value + "000").Substring(0, 3));
                }
                try
                {
                    return new DateTime(
                        int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value),
                        int.Parse(m.Groups[4].Value), int.Parse(m.Groups[5].Value), int.Parse(m.Groups[6].Value), sec, DateTimeKind.Unspecified
                    );
                }
                catch (ArgumentOutOfRangeException)
                {
                    return null;
                }
            }
            else
                return null;
        }
    }
}
