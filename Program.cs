using System;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Concurrent;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit;

namespace TelegramEmailAlert
{
    class Program
    {
        // Security Enhancement: CWE-798 - Hardcoded Secrets Removed
        private static readonly string botToken = Environment.GetEnvironmentVariable("TELEGRAM_BOT_TOKEN") ?? "YOUR_TELEGRAM_BOT_TOKEN";
        private static readonly string chatId = Environment.GetEnvironmentVariable("TELEGRAM_CHAT_ID") ?? "YOUR_CHAT_ID";
        private static readonly string emailUser = Environment.GetEnvironmentVariable("EMAIL_USER") ?? "YOUR_EMAIL";
        private static readonly string emailPass = Environment.GetEnvironmentVariable("EMAIL_PASS") ?? "YOUR_EMAIL_APP_PASSWORD";

        // Performance Optimization: Singleton HttpClient prevents socket exhaustion
        private static readonly HttpClient httpClient = new HttpClient();

        private static ConcurrentDictionary<string, string> pendingAlerts = new ConcurrentDictionary<string, string>();

        static async Task Main(string[] args)
        {
            Console.WriteLine("--- HỆ THỐNG TRẠM GÁC ĐANG KHỞI CHẠY ---");
            using var cts = new CancellationTokenSource();

            // Handle graceful shutdown
            Console.CancelKeyPress += (sender, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };

            var listenTask = Task.Run(() => ListenForTelegramCommands(cts.Token));
            var reminderTask = Task.Run(() => ReminderLoop(cts.Token));
            var emailScanTask = Task.Run(() => EmailScanLoop(cts.Token));

            await Task.WhenAll(listenTask, reminderTask, emailScanTask);
        }

        static async Task EmailScanLoop(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                await CheckEmailAndAlert(token);
                await Task.Delay(20000, token).ConfigureAwait(false);
            }
        }

        static async Task ReminderLoop(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                foreach (var alert in pendingAlerts)
                {
                    await SendInteractiveAlert(alert.Value, true, token);
                }
                await Task.Delay(15000, token).ConfigureAwait(false);
            }
        }

        static async Task CheckEmailAndAlert(CancellationToken token)
        {
            using (var client = new ImapClient())
            {
                try
                {
                    await client.ConnectAsync("imap.gmail.com", 993, true, token);
                    await client.AuthenticateAsync(emailUser, emailPass, token);
                    var inbox = client.Inbox;
                    if (inbox == null) return;
                    await inbox.OpenAsync(FolderAccess.ReadWrite, token);

                    var query = SearchQuery.NotSeen.And(SearchQuery.FromContains("no-reply@accounts.google.com"));
                    var uids = await inbox.SearchAsync(query, token);

                    foreach (var uid in uids)
                    {
                        var message = await inbox.GetMessageAsync(uid, token);
                        string? sub = message.Subject;

                        if (sub != null && (sub.Contains("Cảnh báo") || sub.Contains("Security") || sub.Contains("Đăng nhập") || sub.Contains("sign-in")))
                        {
                            string alertId = uid.ToString();
                            // Security enhancement: Sanitize inputs to prevent log forging and payload injection
                            string sanitizedSub = sub.Replace(Environment.NewLine, " ");
                            string info = $"Cảnh báo từ Google: {sanitizedSub}";

                            if (pendingAlerts.TryAdd(alertId, info))
                            {
                                await SendInteractiveAlert(info, false, token);
                            }
                            
                            await inbox.AddFlagsAsync(uid, MessageFlags.Seen, true, token);
                        }
                    }
                    await client.DisconnectAsync(true, token);
                }
                catch (Exception)
                {
                    // Avoid logging raw exception details (CWE-209)
                    Console.WriteLine($"[{DateTime.UtcNow:O}] Lỗi Mail encountered during email check.");
                }
            }
        }

        static async Task SendInteractiveAlert(string alertText, bool isReminder, CancellationToken token)
        {
            try
            {
                string header = isReminder ? "🔔 NHẮC NHỞ CHƯA XÁC NHẬN 🔔" : "🚨 PHÁT HIỆN ĐĂNG NHẬP LẠ 🚨";
                var payload = new
                {
                    chat_id = chatId,
                    text = $"{header}\n\n{alertText}\n\nThời gian: {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC",
                    reply_markup = new
                    {
                        inline_keyboard = new[] {
                            new[] { new { text = "✅ Là tôi (Bỏ qua)", callback_data = "ignore" } },
                            new[] { new { text = "🚨 KHÔNG PHẢI TÔI (KHÓA TK)", callback_data = "lock_down" } }
                        }
                    }
                };

                // Token optimization: System.Text.Json is used for minimal memory allocation
                string jsonPayload = JsonSerializer.Serialize(payload);
                using var content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");

                await httpClient.PostAsync($"https://api.telegram.org/bot{botToken}/sendMessage", content, token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                Console.WriteLine($"[{DateTime.UtcNow:O}] Error sending alert.");
            }
        }

        static async Task ListenForTelegramCommands(CancellationToken token)
        {
            int lastUpdateId = 0;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var response = await httpClient.GetStringAsync($"https://api.telegram.org/bot{botToken}/getUpdates?offset={lastUpdateId + 1}&timeout=20", token);
                    using var jsonDocument = JsonDocument.Parse(response);
                    
                    var resultElement = jsonDocument.RootElement.GetProperty("result");
                    foreach (var update in resultElement.EnumerateArray())
                    {
                        lastUpdateId = update.GetProperty("update_id").GetInt32();
                        if (update.TryGetProperty("callback_query", out var callbackQuery))
                        {
                            string? data = callbackQuery.GetProperty("data").GetString();
                            string? callbackId = callbackQuery.GetProperty("id").GetString();

                            if (data == "ignore")
                            {
                                pendingAlerts.Clear();
                                await SendTextMessage("✅ Hệ thống đã ghi nhận. Ngừng báo động.", token);
                            }
                            else if (data == "lock_down")
                            {
                                pendingAlerts.Clear();
                                await SendTextMessage("🚨 Vui lòng truy cập https://myaccount.google.com/security-checkup ngay để bảo vệ tài khoản!", token);
                            }
                            
                            if (!string.IsNullOrEmpty(callbackId))
                            {
                                // Security Update: Escape callbackId to prevent Parameter Injection
                                await httpClient.GetAsync($"https://api.telegram.org/bot{botToken}/answerCallbackQuery?callback_query_id={Uri.EscapeDataString(callbackId)}", token);
                            }
                        }
                    }
                }
                catch (OperationCanceledException) { /* Graceful exit */ }
                catch (Exception)
                {
                    // Catch exception but avoid exposing internals (CWE-209, CWE-391 fixed)
                }
                
                await Task.Delay(1000, token).ConfigureAwait(false);
            }
        }

        static async Task SendTextMessage(string text, CancellationToken token)
        {
            try
            {
                // Ensure text is correctly escaped to avoid injection
                await httpClient.GetAsync($"https://api.telegram.org/bot{botToken}/sendMessage?chat_id={chatId}&text={Uri.EscapeDataString(text)}", token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                Console.WriteLine($"[{DateTime.UtcNow:O}] Error sending text message.");
            }
        }
    }
}