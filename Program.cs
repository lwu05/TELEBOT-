using System;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using System.Collections.Concurrent;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit;
using MimeKit;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace TelegramEmailAlert
{
    class Program
    {
        private static readonly string botToken = "8703669894:AAEbgf7HiVVFumFw-_PKWbHOwDRF1F99ui8";
        private static readonly string chatId = "8771459530";
        private static readonly string emailUser = "nguyenthanhluu2005@gmail.com";
        private static readonly string emailPass = "cfztrcoxbwqzxwyd";

        // Lưu danh sách cảnh báo cần nhắc nhở
        private static ConcurrentDictionary<string, string> pendingAlerts = new ConcurrentDictionary<string, string>();

        static async Task Main(string[] args)
        {
            Console.WriteLine("--- HỆ THỐNG TRẠM GÁC ĐANG KHỞI CHẠY ---");

            // Luồng 1: Lắng nghe nút bấm từ Telegram
            _ = Task.Run(() => ListenForTelegramCommands());

            // Luồng 2: Nhắc nhở liên tục sau mỗi 15 giây nếu chưa nhấn nút
            _ = Task.Run(async () => {
                while (true) {
                    foreach (var alert in pendingAlerts) {
                        await SendInteractiveAlert(alert.Value, true);
                    }
                    await Task.Delay(15000); 
                }
            });

            // Luồng chính: Quét Email
            while (true)
            {
                await CheckEmailAndAlert();
                await Task.Delay(20000); 
            }
        }

        static async Task CheckEmailAndAlert()
        {
            using (var client = new ImapClient())
            {
                try
                {
                    await client.ConnectAsync("imap.gmail.com", 993, true);
                    await client.AuthenticateAsync(emailUser, emailPass);
                    var inbox = client.Inbox;
                    await inbox.OpenAsync(FolderAccess.ReadWrite);

                    // Quét các mail chưa đọc từ hệ thống Google
                    var query = SearchQuery.NotSeen.And(SearchQuery.FromContains("no-reply@accounts.google.com"));
                    var uids = await inbox.SearchAsync(query);

                    foreach (var uid in uids)
                    {
                        var message = await inbox.GetMessageAsync(uid);
                        string sub = message.Subject;

                        // Kiểm tra tiêu đề tiếng Anh/Việt
                        if (sub.Contains("Cảnh báo") || sub.Contains("Security") || sub.Contains("Đăng nhập") || sub.Contains("sign-in"))
                        {
                            string alertId = uid.ToString();
                            string info = $"Cảnh báo từ Google: {sub}";

                            if (pendingAlerts.TryAdd(alertId, info)) {
                                // Gửi tin nhắn báo động đầu tiên ngay lập tức
                                await SendInteractiveAlert(info, false);
                            }
                            
                            // Đánh dấu đã đọc để không quét lại lần sau
                            await inbox.AddFlagsAsync(uid, MessageFlags.Seen, true);
                        }
                    }
                    await client.DisconnectAsync(true);
                }
                catch (Exception ex) { Console.WriteLine($"[{DateTime.Now}] Lỗi Mail: {ex.Message}"); }
            }
        }

        static async Task SendInteractiveAlert(string alertText, bool isReminder)
        {
            using (var httpClient = new HttpClient())
            {
                string header = isReminder ? "🔔 NHẮC NHỞ CHƯA XÁC NHẬN 🔔" : "🚨 PHÁT HIỆN ĐĂNG NHẬP LẠ 🚨";
                var keyboard = new {
                    inline_keyboard = new[] {
                        new[] { new { text = "✅ Là tôi (Bỏ qua)", callback_data = "ignore" } },
                        new[] { new { text = "🚨 KHÔNG PHẢI TÔI (KHÓA TK)", callback_data = "lock_down" } }
                    }
                };

                var payload = new {
                    chat_id = chatId,
                    text = $"{header}\n\n{alertText}\n\nThời gian: {DateTime.Now:HH:mm:ss}",
                    reply_markup = keyboard
                };

                await httpClient.PostAsync($"https://api.telegram.org/bot{botToken}/sendMessage", 
                    new StringContent(JsonConvert.SerializeObject(payload), Encoding.UTF8, "application/json"));
            }
        }

        static async Task ListenForTelegramCommands()
        {
            int lastUpdateId = 0;
            using (var httpClient = new HttpClient()) {
                while (true) {
                    try {
                        var response = await httpClient.GetStringAsync($"https://api.telegram.org/bot{botToken}/getUpdates?offset={lastUpdateId + 1}&timeout=20");
                        var updates = JObject.Parse(response);

                        foreach (var update in updates["result"]) {
                            lastUpdateId = (int)update["update_id"];
                            if (update["callback_query"] != null) {
                                string data = (string)update["callback_query"]["data"];
                                string callbackId = (string)update["callback_query"]["id"];

                                if (data == "ignore") {
                                    pendingAlerts.Clear();
                                    await SendTextMessage("✅ Hệ thống đã ghi nhận. Ngừng báo động.");
                                } else if (data == "lock_down") {
                                    pendingAlerts.Clear();
                                    await SendTextMessage("🚨 Vui lòng truy cập https://myaccount.google.com/security-checkup ngay để bảo vệ tài khoản!");
                                }
                                await httpClient.GetAsync($"https://api.telegram.org/bot{botToken}/answerCallbackQuery?callback_query_id={callbackId}");
                            }
                        }
                    } catch { }
                    await Task.Delay(1000);
                }
            }
        }

        static async Task SendTextMessage(string text) {
            using (var client = new HttpClient())
                await client.GetAsync($"https://api.telegram.org/bot{botToken}/sendMessage?chat_id={chatId}&text={Uri.EscapeDataString(text)}");
        }
    }
}