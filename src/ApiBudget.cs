using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace CodexQuotaPet
{
    // Personal API organization settings. Never serialize this object into diagnostics.
    internal sealed class ApiBudgetSettings
    {
        public decimal MonthlyUsd { get; set; }
        public int RenewalDayUtc { get; set; }
        public string ProtectedKey { get; set; }
        public long? CheckedAtUnix { get; set; }
        // A recorded dashboard amount takes precedence over a confirmed grant estimate.
        public decimal? CheckedBalanceUsd { get; set; }

        internal static string FilePath { get { return Path.Combine(Program.DataDirectory, "api-budget.json"); } }

        internal void Validate()
        {
            if (MonthlyUsd <= 0 || MonthlyUsd > 1000000000m || MonthlyUsd != Decimal.Round(MonthlyUsd, 2) ||
                RenewalDayUtc < 1 || RenewalDayUtc > 31)
                throw new InvalidDataException("Invalid allowance or renewal day");
            if (CheckedBalanceUsd.HasValue && (!CheckedAtUnix.HasValue || !ValidDashboardBalance(CheckedBalanceUsd.Value)))
                throw new InvalidDataException("Invalid dashboard balance");
        }

        internal static bool ValidDashboardBalance(decimal value)
        {
            return value >= -1000000000m && value <= 1000000000m && value == Decimal.Round(value, 2);
        }

        internal bool CheckedThisCycle(DateTime now)
        {
            return CheckedAtUnix.HasValue && CheckedAtUnix.Value <= ApiCosts.Unix(now) &&
                CheckedAtUnix.Value >= ApiCosts.Unix(ApiCosts.CycleStart(now, RenewalDayUtc));
        }

        internal bool CanEstimate(DateTime now)
        {
            return CheckedThisCycle(now) && !CheckedBalanceUsd.HasValue && !String.IsNullOrEmpty(ProtectedKey);
        }

        internal static ApiBudgetSettings Load()
        {
            if (!File.Exists(FilePath)) return null;
            if (new FileInfo(FilePath).Length > 32768) throw new InvalidDataException();
            var result = new JavaScriptSerializer().Deserialize<ApiBudgetSettings>(File.ReadAllText(FilePath));
            if (result == null) throw new InvalidDataException();
            result.Validate();
            return result;
        }

        internal void Save()
        {
            Validate();
            Directory.CreateDirectory(Program.DataDirectory);
            string temp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, new JavaScriptSerializer().Serialize(this), new UTF8Encoding(false));
                if (File.Exists(FilePath)) File.Replace(temp, FilePath, null);
                else File.Move(temp, FilePath);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        internal static string ProtectKey(string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            try { return Convert.ToBase64String(ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser)); }
            finally { Array.Clear(bytes, 0, bytes.Length); }
        }

        internal string ReadKey()
        {
            byte[] bytes = ProtectedData.Unprotect(Convert.FromBase64String(ProtectedKey), null, DataProtectionScope.CurrentUser);
            try { return Encoding.UTF8.GetString(bytes); }
            finally { Array.Clear(bytes, 0, bytes.Length); }
        }
    }

    internal static class ApiCosts
    {
        private static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private const string Endpoint = "https://api.openai.com/v1/organization/costs";
        internal static long Unix(DateTime utc) { return (utc.Ticks - Epoch.Ticks) / TimeSpan.TicksPerSecond; }

        internal static DateTime CycleStart(DateTime utc, int day)
        {
            // Reapply the original day each month (e.g. Jan 30, Feb 28, Mar 30).
            var month = new DateTime(utc.Year, utc.Month, 1, 0, 0, 0, DateTimeKind.Utc);
            if (utc.Day < Math.Min(day, DateTime.DaysInMonth(month.Year, month.Month))) month = month.AddMonths(-1);
            return month.AddDays(Math.Min(day, DateTime.DaysInMonth(month.Year, month.Month)) - 1);
        }

        internal static string Remaining(decimal grant, decimal spent)
        {
            decimal remaining = grant - Math.Min(grant, Math.Max(0m, spent));
            return FormatUsd(remaining);
        }

        internal static string FormatUsd(decimal amount)
        {
            return (amount < 0 ? "-US$" : "US$") + Math.Abs(amount).ToString("#,0.00", CultureInfo.InvariantCulture);
        }

        internal static decimal Read(DateTime start, DateTime end, string key, CancellationToken cancel)
        {
            if (Unix(start) >= Unix(end)) throw new InvalidDataException("Empty billing interval");
            string query = Endpoint + "?start_time=" + Unix(start).ToString(CultureInfo.InvariantCulture) +
                "&end_time=" + Unix(end).ToString(CultureInfo.InvariantCulture) + "&bucket_width=1d&limit=32";
            return SumPages(delegate(string cursor)
            {
                cancel.ThrowIfCancellationRequested();
                string uri = cursor == null ? query : query + "&page=" + Uri.EscapeDataString(cursor);
                var request = (HttpWebRequest)WebRequest.Create(uri);
                request.Method = "GET";
                request.Accept = "application/json";
                request.AllowAutoRedirect = false;
                request.Timeout = request.ReadWriteTimeout = 15000;
                request.Headers[HttpRequestHeader.Authorization] = "Bearer " + key;
                using (cancel.Register(request.Abort))
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    if (response.StatusCode != HttpStatusCode.OK) throw new InvalidDataException("Unexpected status");
                    using (var reader = new StreamReader(response.GetResponseStream()))
                    {
                        var body = new StringBuilder();
                        var buffer = new char[4096];
                        int count;
                        while ((count = reader.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            if (body.Length + count > 2097152) throw new InvalidDataException("Cost response too large");
                            body.Append(buffer, 0, count);
                        }
                        return body.ToString();
                    }
                }
            });
        }

        // Finish every page before publishing the total. An empty results list is valid;
        // a missing amount or a page error must never become a full grant balance.
        internal static decimal SumPages(Func<string, string> fetch)
        {
            var json = new JavaScriptSerializer();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string cursor = null;
            decimal total = 0m;
            for (int page = 0; page < 16; page++)
            {
                var root = json.DeserializeObject(fetch(cursor)) as Dictionary<string, object>;
                foreach (object bucket in Field<object[]>(root, "data"))
                    foreach (object entry in Field<object[]>(bucket, "results"))
                    {
                        var amount = Field<Dictionary<string, object>>(entry, "amount");
                        if (!String.Equals(Field<string>(amount, "currency"), "usd", StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("Unsupported currency");
                        object value = Field<object>(amount, "value");
                        if (!(value is decimal || value is int || value is long || value is double))
                            throw new InvalidDataException("Invalid cost");
                        total += Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                    }
                if (!Field<bool>(root, "has_more")) return total;
                cursor = Field<string>(root, "next_page");
                if (String.IsNullOrWhiteSpace(cursor) || cursor.Length > 4096 || !seen.Add(cursor))
                    throw new InvalidDataException("Invalid costs cursor");
            }
            throw new InvalidDataException("Too many cost pages");
        }

        private static T Field<T>(object source, string key)
        {
            var map = source as Dictionary<string, object>;
            object value;
            if (map == null || !map.TryGetValue(key, out value) || !(value is T))
                throw new InvalidDataException("Incomplete costs response");
            return (T)value;
        }
    }

    // Called from the desktop dispatcher. Networking runs on a background task;
    // replacing the settings cancels and invalidates any in-flight organization read.
    internal sealed class ApiBudgetReader : IDisposable
    {
        internal ApiBudgetSettings Settings { get; private set; }
        private CancellationTokenSource active;
        private DateTime nextAttempt, lastRead, sampleCycle, attemptedCycle;
        private decimal spend;
        private string status = "未设置";

        internal void LoadFromDisk()
        {
            try { Configure(ApiBudgetSettings.Load()); }
            catch (Exception) { status = "设置不可用"; }
        }

        internal void Configure(ApiBudgetSettings settings)
        {
            Dispose();
            Settings = settings;
            lastRead = nextAttempt = attemptedCycle = DateTime.MinValue;
            status = settings == null ? "未设置" : "待查询";
        }

        internal void Tick(DateTime now, bool force)
        {
            var settings = Settings;
            if (settings == null || !settings.CanEstimate(now) || active != null) return;
            DateTime cycle = ApiCosts.CycleStart(now, settings.RenewalDayUtc);
            if (!force && now < nextAttempt && cycle == attemptedCycle) return;
            attemptedCycle = cycle;
            Query(settings, cycle, now);
        }

        private async void Query(ApiBudgetSettings settings, DateTime cycle, DateTime end)
        {
            using (var request = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
            {
                active = request;
                try
                {
                    decimal total = await Task.Run(() => ApiCosts.Read(cycle, end, settings.ReadKey(), request.Token));
                    if (active != request || Settings != settings) return;
                    spend = total;
                    lastRead = end;
                    sampleCycle = cycle;
                    nextAttempt = DateTime.UtcNow.AddSeconds(60);
                    status = "";
                }
                catch (WebException e)
                {
                    using (var response = e.Response as HttpWebResponse)
                    {
                        if (active != request) return;
                        bool denied = response != null && (response.StatusCode == HttpStatusCode.Forbidden || response.StatusCode == HttpStatusCode.Unauthorized);
                        bool limited = response != null && (int)response.StatusCode == 429;
                        status = denied ? "请检查密钥权限" : limited ? "查询限频" : "查询失败";
                        nextAttempt = denied ? DateTime.MaxValue : DateTime.UtcNow.AddMinutes(limited ? 5 : 1);
                    }
                }
                catch (Exception)
                {
                    if (active != request) return;
                    status = "暂不可用";
                    nextAttempt = DateTime.UtcNow.AddMinutes(1);
                }
                finally { if (active == request) active = null; }
            }
        }

        internal string Display(DateTime now)
        {
            var settings = Settings;
            if (settings == null) return status;
            if (!settings.CheckedThisCycle(now)) return "待核对到账";
            if (settings.CheckedBalanceUsd.HasValue)
            {
                var checkedAt = DateTimeOffset.FromUnixTimeSeconds(settings.CheckedAtUnix.Value).ToOffset(TimeSpan.FromHours(8));
                return ApiCosts.FormatUsd(settings.CheckedBalanceUsd.Value) + "（账单 " +
                    checkedAt.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture) + "）";
            }
            if (!settings.CanEstimate(now)) return "待配置密钥";
            DateTime cycle = ApiCosts.CycleStart(now, settings.RenewalDayUtc);
            if (!String.IsNullOrEmpty(status)) return status;
            if (sampleCycle != cycle || lastRead == DateTime.MinValue) return "待查询";
            if (now - lastRead >= TimeSpan.FromSeconds(90)) return "待更新";
            return "约 " + ApiCosts.Remaining(settings.MonthlyUsd, spend);
        }

        public void Dispose()
        {
            var request = active;
            active = null;
            if (request != null) request.Cancel();
        }
    }
}
