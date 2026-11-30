using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton<DeskStore>();
builder.Services.AddSingleton<AutoPromoService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AutoPromoService>());

var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api/state", (DeskStore s) => Results.Ok(s.GetPublicState()));

app.MapGet("/api/track/{token}", (DeskStore s, string token) =>
{
    var ord = s.GetOrderByToken(token.Trim().ToUpper());
    if (ord == null) return Results.NotFound(new { ok = false });
    var elapsedSec = (int)(DateTime.UtcNow - ord.CreatedUtc).TotalSeconds;
    var remSec = Math.Max(0, 3600 - elapsedSec);
    return Results.Ok(new
    {
        ok = true,
        token = ord.Token,
        fund = ord.Fund,
        usdt = ord.Usdt,
        inr = ord.Inr,
        status = ord.Status,
        payoutSlipUrl = ord.PayoutSlipUrl,
        remSeconds = remSec
    });
});

app.MapPost("/api/admin/login", (DeskStore s, PassReq req) =>
    s.CheckPassword(req.Password) ? Results.Ok(new { ok = true }) : Results.Unauthorized());

app.MapPost("/api/admin/password", (DeskStore s, ChangePassReq req) =>
{
    if (!s.CheckPassword(req.OldPassword) || string.IsNullOrWhiteSpace(req.NewPassword))
        return Results.BadRequest(new { ok = false });
    s.UpdatePassword(req.NewPassword.Trim());
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/admin/toggle-desk", (DeskStore s, ToggleReq req) =>
{
    if (!s.CheckPassword(req.Password)) return Results.Unauthorized();
    s.SetDeskOpen(req.IsOpen);
    return Results.Ok(new { ok = true, isOpen = s.IsDeskOpen });
});

app.MapPost("/api/admin/state", (DeskStore s, PassReq req) =>
    s.CheckPassword(req.Password) ? Results.Ok(s.GetAdminState()) : Results.Unauthorized());

app.MapPost("/api/rates", (DeskStore s, RatesUpdateReq req) =>
{
    if (!s.CheckPassword(req.Password)) return Results.Unauthorized();
    s.UpdateRatesAndMins(req.Rates, req.MinLimits);
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/settings", (DeskStore s, SettingsUpdateReq req) =>
{
    if (!s.CheckPassword(req.Password)) return Results.Unauthorized();
    s.UpdateSettings(req.Settings);
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/admin/test-promo", async (DeskStore s, AutoPromoService promo, PassReq req) =>
{
    if (!s.CheckPassword(req.Password)) return Results.Unauthorized();
    await promo.SendPromoOnceAsync();
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/upload-qr", async (HttpRequest req, DeskStore s, IWebHostEnvironment env) =>
{
    if (!req.HasFormContentType) return Results.BadRequest();
    var form = await req.ReadFormAsync();
    if (!s.CheckPassword(form["password"].ToString())) return Results.Unauthorized();
    var file = form.Files.GetFile("qr");
    if (file == null || file.Length == 0) return Results.BadRequest();
    var www = Path.Combine(env.ContentRootPath, "wwwroot");
    Directory.CreateDirectory(www);
    var ext = Path.GetExtension(file.FileName).ToLower();
    if (ext != ".jpg" && ext != ".jpeg" && ext != ".png" && ext != ".webp") ext = ".jpg";
    var fname = "custom-qr" + ext;
    using var fs = new FileStream(Path.Combine(www, fname), FileMode.Create);
    await file.CopyToAsync(fs);
    s.SetQrUrl("/" + fname);
    return Results.Ok(new { ok = true, url = "/" + fname });
});

app.MapPost("/api/order", async (HttpRequest req, DeskStore s, IWebHostEnvironment env) =>
{
    if (!s.IsDeskOpen) return Results.BadRequest(new { ok = false, msg = "Desk is currently closed!" });
    if (!req.HasFormContentType) return Results.BadRequest();
    var form = await req.ReadFormAsync();
    var fund = form["fund"].ToString().ToLower();
    decimal.TryParse(form["usdt"].ToString(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var usdt);
    var holder = form["holder"].ToString().Trim();
    var accNo = form["accNo"].ToString().Trim();
    var ifsc = form["ifsc"].ToString().Trim().ToUpper();
    var receipt = form.Files.GetFile("receipt");

    if (receipt == null || receipt.Length == 0 || !s.ValidateOrder(fund, usdt, holder, accNo, ifsc))
        return Results.BadRequest(new { ok = false, msg = "Invalid order or minimum USDT condition not met." });

    var recDir = Path.Combine(env.ContentRootPath, "wwwroot", "receipts");
    Directory.CreateDirectory(recDir);
    var token = "QL-" + Random.Shared.Next(100000, 999999);
    var ext = Path.GetExtension(receipt.FileName);
    if (string.IsNullOrWhiteSpace(ext)) ext = ".jpg";
    var fileName = $"{token}{ext}";
    var fullPath = Path.Combine(recDir, fileName);

    using (var fs = new FileStream(fullPath, FileMode.Create))
        await receipt.CopyToAsync(fs);

    var ord = s.AddOrder(token, fund, usdt, holder, accNo, ifsc, $"/receipts/{fileName}", fullPath);
    await s.NotifyTelegramWithReceipt(ord, fullPath);
    return Results.Ok(new { ok = true, token = ord.Token, inr = ord.Inr });
});

app.MapPost("/api/mark-paid-with-slip", async (HttpRequest req, DeskStore s, IWebHostEnvironment env) =>
{
    if (!req.HasFormContentType) return Results.BadRequest();
    var form = await req.ReadFormAsync();
    if (!s.CheckPassword(form["password"].ToString())) return Results.Unauthorized();
    var token = form["token"].ToString().Trim().ToUpper();
    var slip = form.Files.GetFile("slip");
    if (slip == null || slip.Length == 0)
        return Results.BadRequest(new { ok = false, msg = "INR payment slip screenshot is mandatory!" });

    var recDir = Path.Combine(env.ContentRootPath, "wwwroot", "receipts");
    Directory.CreateDirectory(recDir);
    var ext = Path.GetExtension(slip.FileName);
    if (string.IsNullOrWhiteSpace(ext)) ext = ".jpg";
    var fileName = $"{token}-INR-PAID{ext}";
    var fullPath = Path.Combine(recDir, fileName);

    using (var fs = new FileStream(fullPath, FileMode.Create))
        await slip.CopyToAsync(fs);

    s.MarkPaidWithSlip(token, $"/receipts/{fileName}", fullPath);
    return Results.Ok(new { ok = true });
});

var port = Environment.GetEnvironmentVariable("PORT") ?? "10000";
app.Run($"http://0.0.0:{port}");
public record PassReq(string Password);
public record ChangePassReq(string OldPassword, string NewPassword);
public record ToggleReq(string Password, bool IsOpen);
public record RatesUpdateReq(string Password, Dictionary<string, decimal> Rates, Dictionary<string, decimal> MinLimits);
public record SettingsUpdateReq(string Password, AppSettings Settings);

public class AppSettings
{
    public string Wallet { get; set; } = "TBMdnk1sTcAxSjb9b129cvkRs6eb9TQzgt";
    public string PromoText { get; set; } = "";
    public string ExchangeLink { get; set; } = "https://t.me";
    public string EnquiryLink { get; set; } = "https://t.me";
}

public class OrderItem
{
    public string Token { get; set; } = "";
    public string Fund { get; set; } = "";
    public decimal Usdt { get; set; }
    public decimal Rate { get; set; }
    public decimal Inr { get; set; }
    public string Holder { get; set; } = "";
    public string AccNo { get; set; } = "";
    public string Ifsc { get; set; } = "";
    public string ReceiptUrl { get; set; } = "";
    public string FilePath { get; set; } = "";
    public string PayoutSlipUrl { get; set; } = "";
    public string PayoutFilePath { get; set; } = "";
    public string Status { get; set; } = "Pending";
    public DateTime CreatedUtc { get; set; }
    public string TimeIst { get; set; } = "";
}

public class DeskStore
{
    public string BotToken => "8966497015:AAH32L6Yy4Gi7Oz6-zPH-IhSgKPuK-mbBdY";
    public string AdminChatId => "8956956503";
    public string PromoTarget => "@QianLinkpayments";
    public string ChineseChannelTarget => "@QiaanLink";

    private readonly object _lock = new();
    private string _adminPass = "SAMAR@0219";
    public bool IsDeskOpen { get; private set; } = true;
    public string QrUrl { get; private set; } = "";
    private Dictionary<string, decimal> _rates = new() { ["gaming"] = 104m, ["stock"] = 117m, ["mix"] = 128m, ["pure"] = 145m };
    private Dictionary<string, decimal> _mins = new() { ["gaming"] = 1000m, ["stock"] = 1500m, ["mix"] = 2000m, ["pure"] = 2500m };
    public AppSettings Settings { get; private set; } = new();
    private List<OrderItem> _orders = new();

    public bool CheckPassword(string p) { lock (_lock) return p == _adminPass; }
    public void UpdatePassword(string np) { lock (_lock) _adminPass = np; }
    public void SetDeskOpen(bool open) { lock (_lock) IsDeskOpen = open; }
    public void SetQrUrl(string u) { lock (_lock) QrUrl = u; }

    public void CleanupOldRecords()
    {
        lock (_lock)
        {
            var cutoff = DateTime.UtcNow.AddDays(-3);
            var expired = _orders.Where(o => o.CreatedUtc < cutoff).ToList();
            foreach (var o in expired)
            {
                try { if (!string.IsNullOrEmpty(o.FilePath) && File.Exists(o.FilePath)) File.Delete(o.FilePath); } catch { }
                try { if (!string.IsNullOrEmpty(o.PayoutFilePath) && File.Exists(o.PayoutFilePath)) File.Delete(o.PayoutFilePath); } catch { }
            }
            _orders.RemoveAll(o => o.CreatedUtc < cutoff);
        }
    }

    public object GetPublicState()
    {
        CleanupOldRecords();
        lock (_lock) return new { isOpen = IsDeskOpen, rates = _rates, minLimits = _mins, settings = Settings, qrUrl = QrUrl };
    }

    public object GetAdminState()
    {
        CleanupOldRecords();
        lock (_lock) return new { isOpen = IsDeskOpen, rates = _rates, minLimits = _mins, settings = Settings, orders = _orders, qrUrl = QrUrl };
    }

    public void UpdateRatesAndMins(Dictionary<string, decimal> r, Dictionary<string, decimal> m)
    {
        lock (_lock)
        {
            foreach (var kv in r) if (_rates.ContainsKey(kv.Key)) _rates[kv.Key] = kv.Value;
            foreach (var kv in m) if (_mins.ContainsKey(kv.Key)) _mins[kv.Key] = kv.Value;
        }
    }

    public void UpdateSettings(AppSettings cfg) { lock (_lock) Settings = cfg; }

    public bool ValidateOrder(string fund, decimal usdt, string holder, string accNo, string ifsc)
    {
        lock (_lock)
        {
            if (!_rates.ContainsKey(fund) || !_mins.ContainsKey(fund)) return false;
            if (usdt < _mins[fund]) return false;
            return !string.IsNullOrWhiteSpace(holder) && !string.IsNullOrWhiteSpace(accNo) && !string.IsNullOrWhiteSpace(ifsc);
        }
    }

    public OrderItem AddOrder(string token, string fund, decimal usdt, string holder, string accNo, string ifsc, string recUrl, string filePath)
    {
        CleanupOldRecords();
        lock (_lock)
        {
            var rate = _rates[fund];
            var now = DateTime.UtcNow;
            var displayFund = fund == "pure" ? "RED" : fund.ToUpper();
            var item = new OrderItem
            {
                Token = token,
                Fund = displayFund,
                Usdt = usdt,
                Rate = rate,
                Inr = Math.Round(usdt * rate, 2),
                Holder = holder,
                AccNo = accNo,
                Ifsc = ifsc,
                ReceiptUrl = recUrl,
                FilePath = filePath,
                Status = "Pending",
                CreatedUtc = now,
                TimeIst = now.AddHours(5.5).ToString("dd MMM yyyy, hh:mm tt")
            };
            _orders.Insert(0, item);
            return item;
        }
    }

    public void MarkPaidWithSlip(string token, string slipUrl, string slipPath)
    {
        lock (_lock)
        {
            var x = _orders.FirstOrDefault(i => i.Token == token);
            if (x != null)
            {
                x.Status = "Paid";
                x.PayoutSlipUrl = slipUrl;
                x.PayoutFilePath = slipPath;
            }
        }
    }

    public OrderItem? GetOrderByToken(string token)
    {
        CleanupOldRecords();
        lock (_lock) return _orders.FirstOrDefault(i => i.Token == token);
    }

    public async Task NotifyTelegramWithReceipt(OrderItem o, string filePath)
    {
        try
        {
            using var c = new HttpClient();
            string apiBase = "https://" + "api.telegram.org" + "/bot" + BotToken;
            string msg = $"🔔 <b>NEW DEPOSIT ORDER ({o.Token})</b>\n\n" +
                         $"📂 Fund: <b>{o.Fund} FUNDS</b>\n" +
                         $"💵 USDT: <b>{o.Usdt} USDT</b> @ ₹{o.Rate}\n" +
                         $"💰 Total INR: <b>₹{o.Inr:N2}</b>\n\n" +
                         $"🏦 <b>Bank Payout Details:</b>\n" +
                         $"• Name: <code>{o.Holder}</code>\n" +
                         $"• A/C No: <code>{o.AccNo}</code>\n" +
                         $"• IFSC: <code>{o.Ifsc}</code>\n\n" +
                         $"🕒 Time: {o.TimeIst}";

            var txtForm = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("chat_id", AdminChatId),
                new KeyValuePair<string, string>("text", msg),
                new KeyValuePair<string, string>("parse_mode", "HTML")
            });
            await c.PostAsync(apiBase + "/sendMessage", txtForm);

            using var mp = new MultipartFormDataContent();
            mp.Add(new StringContent(AdminChatId), "chat_id");
            mp.Add(new StringContent($"🧾 Payment Receipt ({o.Token})"), "caption");
            var fileBytes = await File.ReadAllBytesAsync(filePath);
            var fileContent = new ByteArrayContent(fileBytes);
            fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("application/octet-stream");
            mp.Add(fileContent, "document", Path.GetFileName(filePath));

            await c.PostAsync(apiBase + "/sendDocument", mp);
        }
        catch { }
    }
}
public class AutoPromoService : BackgroundService
{
    private readonly DeskStore _store;
    private int _tick = 0;
    public AutoPromoService(DeskStore store) { _store = store; }

    private static string ToStylishBold(string text)
    {
        var sb = new StringBuilder(text.Length * 2);
        foreach (char c in text)
        {
            if (c >= 'A' && c <= 'Z') sb.Append(char.ConvertFromUtf32(0x1D5D4 + (c - 'A')));
            else if (c >= 'a' && c <= 'z') sb.Append(char.ConvertFromUtf32(0x1D5EE + (c - 'a')));
            else if (c >= '0' && c <= '9') sb.Append(char.ConvertFromUtf32(0x1D7EC + (c - '0')));
            else sb.Append(c);
        }
        return sb.ToString();
    }

    private static string CleanTrailingEmojis(string line)
    {
        var trimmed = line.Trim();
        while (trimmed.Length > 0)
        {
            char last = trimmed.Last();
            if (char.IsLetterOrDigit(last) || last == ')' || last == '+' || last == ']' || last == '.') break;
            trimmed = trimmed.Substring(0, trimmed.Length - 1).TrimEnd();
        }
        return trimmed.Length > 0 ? trimmed : line.Trim();
    }

    private static string StripLeadingBullet(string line)
    {
        var t = line.Trim();
        var bullets = new[] { "🪩", "➡️", "➡", "🔹", "🔸", "▪️", "•", "-", "*" };
        foreach (var b in bullets)
        {
            if (t.StartsWith(b))
                return t.Substring(b.Length).Trim();
        }
        return "";
    }

    private static string LinkifyMentions(string htmlText)
    {
        return Regex.Replace(
            htmlText,
            @"@[A-Za-z0-9_]{4,}",
            m => $"<a href=\"https://t.me{m.Value.Substring(1)}\">{m.Value}</a>");
    }
    private static async Task<string> TranslateFullTextToChineseAsync(HttpClient c, string text)
    {
        var protectedMentions = new List<string>();
        string safeInput = Regex.Replace(text, @"@[A-Za-z0-9_]{4,}", m =>
        {
            protectedMentions.Add(m.Value);
            return $"__USER{protectedMentions.Count - 1}__";
        });

        string result = safeInput;
        try
        {
            var lines = safeInput.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
            var outLines = new List<string>();
            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line)) { outLines.Add(""); continue; }
                string url = "https://" + "://googleapis.com" + Uri.EscapeDataString(line);
                var jsonStr = await c.GetStringAsync(url);
                using var doc = JsonDocument.Parse(jsonStr);
                var lineSb = new StringBuilder();
                foreach (var seg in doc.RootElement.EnumerateArray())
                {
                    if (seg.ValueKind == JsonValueKind.Array && seg.GetArrayLength() > 0 && seg.ValueKind == JsonValueKind.String)
                        lineSb.Append(seg.GetString());
                }
                string tr = lineSb.ToString();
                outLines.Add(string.IsNullOrWhiteSpace(tr) ? line : tr);
            }
            result = string.Join("\n", outLines);
        }
        catch { }

        var dict = new (string En, string Zh)[]
        {
            ("QIANLINK GLOBAL", "錢鏈國際集團"),
            ("Pay-In Accounts", "代收帳戶"),
            ("Pay-Out Accounts", "代付帳戶"),
            ("Stock + Mixed Fund Account", "股票 + 混合資金帳戶"),
            ("Indian Accounts Needed", "急需印度銀行帳戶"),
            ("Pure Gaming Fund", "純遊戲資金"),
            ("Low minimum deposit required", "最低保證金門檻低"),
            ("F2F Work Available", "支持面對面現場作業"),
            ("Commission Available in both INR/USDT", "佣金支持盧比或泰達幣結算"),
            ("Direct Company from China - Video Call Work Verification Available", "中國直營公司 — 支持視頻通話驗資作業"),
            ("Deposit work only", "僅限保證金模式作業"),
            ("Deposit Only", "僅限保證金模式"),
            ("Deposit", "保證金"),
            ("Account Manager", "客戶經理"),
            ("Owner", "負責人"),
            ("Small Finance Bank", "小型金融銀行"),
            ("Small Finance", "小型金融"),
            ("Gramin Bank", "農村銀行"),
            ("Grameena Bank", "農村銀行"),
            ("Corporate", "企業對公戶"),
            ("Retail", "個人零售戶"),
            ("with Bulk", "帶批量代付"),
            ("Bulk mode", "批量模式"),
            ("Bulk", "批量"),
            ("above", "以上"),
            ("Lakhs", "萬盧比"),
            ("Lakh", "萬盧比"),
            ("USDT", "泰達幣"),
            ("INR", "印度盧比")
        };
        foreach (var (en, zh) in dict)
            result = Regex.Replace(result, Regex.Escape(en), zh, RegexOptions.IgnoreCase);

        for (int i = 0; i < protectedMentions.Count; i++)
            result = Regex.Replace(result, $@"__\s*USER\s*{i}\s*__", protectedMentions.ElementAt(i), RegexOptions.IgnoreCase);

        return result;
    }

    private static string FormatStarBankList(string rawText, int tick, bool isChinese)
    {
        var iconSets = new List<string> { "💎", "✨", "⚡", "🌟" };
        string activeIcon = iconSets.ElementAt(tick % iconSets.Count);
        var lines = rawText.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None);
        var sb = new StringBuilder();
        bool inQuote = false;

        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                if (inQuote) { sb.AppendLine("</blockquote>"); inQuote = false; }
                sb.AppendLine();
                continue;
            }

            if (trimmed.Contains("@"))
            {
                if (inQuote) { sb.AppendLine("</blockquote>"); inQuote = false; }
                var safeLine = LinkifyMentions(WebUtility.HtmlEncode(trimmed));
                sb.AppendLine($"<b>{safeLine}</b>");
                continue;
            }

            string stripped = StripLeadingBullet(trimmed);
            char first = trimmed.FirstOrDefault();
            bool isBankLine = !string.IsNullOrEmpty(stripped) ||
                              (first >= 'A' && first <= 'Z') ||
                              (first >= 'a' && first <= 'z') ||
                              (first >= '0' && first <= '9');

            if (isBankLine)
            {
                if (!inQuote) { sb.AppendLine("<blockquote>"); inQuote = true; }
                string bankRaw = !string.IsNullOrEmpty(stripped) ? stripped : trimmed;
                var cleanBank = CleanTrailingEmojis(bankRaw);
                string finalBank = isChinese ? cleanBank : ToStylishBold(cleanBank);
                sb.AppendLine($"{activeIcon} <b>{WebUtility.HtmlEncode(finalBank)}</b>");
            }
            else
            {
                if (inQuote) { sb.AppendLine("</blockquote>"); inQuote = false; }
                string finalHeader = isChinese ? trimmed : ToStylishBold(trimmed);
                sb.AppendLine($"<b>{WebUtility.HtmlEncode(finalHeader)}</b>");
            }
        }
        if (inQuote) sb.AppendLine("</blockquote>");
        return sb.ToString().Trim();
    }
    public async Task SendPromoOnceAsync(CancellationToken ct = default)
    {
        using var c = new HttpClient();
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0");
        string apiBase = "https://" + "api.telegram.org" + "/bot" + _store.BotToken;
        _store.CleanupOldRecords();
        dynamic st = _store.GetPublicState();
        Dictionary<string, decimal> r = st.rates;
        Dictionary<string, decimal> m = st.minLimits;
        AppSettings cfg = st.settings;

        string msgEn = $"🔥 <b>QIANLINK LIVE USDT ⇄ INR DESK</b>\n\n" +
                       $"🚀 <b>Best Live USDT ⇄ INR Exchange Rates! Instant INR Payout &amp; 24/7 Desk Support.</b>\n\n" +
                       $"🎮 Gaming Fund: <b>₹{r["gaming"]}</b> (Min {m["gaming"]} USDT)\n" +
                       $"📈 Stock Fund: <b>₹{r["stock"]}</b> (Min {m["stock"]} USDT)\n" +
                       $"🔄 Mix Fund: <b>₹{r["mix"]}</b> (Min {m["mix"]} USDT)\n" +
                       $"🔴 Red Fund: <b>₹{r["pure"]}</b> (Min {m["pure"]} USDT)\n\n" +
                       $"⚡ <b>Instant INR Settlement | 100% Safe Desk</b>";
        var kbEn = new
        {
            inline_keyboard = new[]
            {
                new[] { new { text = "💱 Start USDT Work / Exchange", url = cfg.ExchangeLink } },
                new[] { new { text = "💬 Any Enquiry / Live Support", url = cfg.EnquiryLink } }
            }
        };
        await c.PostAsync(apiBase + "/sendMessage", new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("chat_id", _store.PromoTarget),
            new KeyValuePair<string, string>("text", msgEn),
            new KeyValuePair<string, string>("parse_mode", "HTML"),
            new KeyValuePair<string, string>("reply_markup", JsonSerializer.Serialize(kbEn))
        }), ct);

        if (!string.IsNullOrWhiteSpace(cfg.PromoText))
        {
            await Task.Delay(800, ct);
            string styledEn = FormatStarBankList(cfg.PromoText, _tick, false);
            await c.PostAsync(apiBase + "/sendMessage", new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("chat_id", _store.PromoTarget),
                new KeyValuePair<string, string>("text", styledEn),
                new KeyValuePair<string, string>("parse_mode", "HTML")
            }), ct);
        }

        await Task.Delay(1200, ct);

        string msgZh = $"🔥 <b>錢鏈國際 實時泰達幣 ⇄ 印度盧比結算中心</b>\n\n" +
                       $"🚀 <b>全網最優實時匯率！極速盧比下發 &amp; 全天候在線客服支持。</b>\n\n" +
                       $"🎮 遊戲資金：<b>₹{r["gaming"]}</b>（最低 {m["gaming"]} 泰達幣）\n" +
                       $"📈 股票資金：<b>₹{r["stock"]}</b>（最低 {m["stock"]} 泰達幣）\n" +
                       $"🔄 混合資金：<b>₹{r["mix"]}</b>（最低 {m["mix"]} 泰達幣）\n" +
                       $"🔴 純紅資金：<b>₹{r["pure"]}</b>（最低 {m["pure"]} 泰達幣）\n\n" +
                       $"⚡ <b>極速盧比結算 ｜ 100% 安全可靠通道</b>";
        var kbZh = new
        {
            inline_keyboard = new[]
            {
                new[] { new { text = "💱 立即開始業務 / 實時兌換", url = cfg.ExchangeLink } },
                new[] { new { text = "💬 業務諮詢 / 24小時在線客服", url = cfg.EnquiryLink } }
            }
        };
        await c.PostAsync(apiBase + "/sendMessage", new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("chat_id", _store.ChineseChannelTarget),
            new KeyValuePair<string, string>("text", msgZh),
            new KeyValuePair<string, string>("parse_mode", "HTML"),
            new KeyValuePair<string, string>("reply_markup", JsonSerializer.Serialize(kbZh))
        }), ct);

        if (!string.IsNullOrWhiteSpace(cfg.PromoText))
        {
            await Task.Delay(800, ct);
            string translatedRaw = await TranslateFullTextToChineseAsync(c, cfg.PromoText);
            string styledZh = FormatStarBankList(translatedRaw, _tick, true);
            await c.PostAsync(apiBase + "/sendMessage", new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("chat_id", _store.ChineseChannelTarget),
                new KeyValuePair<string, string>("text", styledZh),
                new KeyValuePair<string, string>("parse_mode", "HTML")
            }), ct);
        }

        _tick++;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(10000, stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try { if (_store.IsDeskOpen) await SendPromoOnceAsync(stoppingToken); } catch { }
            await Task.Delay(TimeSpan.FromMinutes(20), stoppingToken);
        }
    }
}
