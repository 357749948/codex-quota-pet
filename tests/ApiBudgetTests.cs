using System;
using System.Collections.Generic;
using System.IO;
using CodexQuotaPet;

internal static class ApiBudgetTests
{
    private static DateTime Utc(int year, int month, int day)
    {
        return new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Utc);
    }

    private static void Require(bool value, string name)
    {
        if (!value) throw new InvalidOperationException("API budget: " + name);
    }

    internal static void Run()
    {
        Require(ApiCosts.CycleStart(Utc(2025, 3, 29), 30) == Utc(2025, 2, 28), "short billing month");
        Require(ApiCosts.CycleStart(Utc(2024, 3, 29), 30) == Utc(2024, 2, 29), "leap year");
        Require(ApiCosts.CycleStart(Utc(2025, 3, 30), 30) == Utc(2025, 3, 30), "anniversary restored after February");
        Require(ApiCosts.CycleStart(Utc(2026, 1, 1), 17) == Utc(2025, 12, 17), "year rollover");
        Require(ApiCosts.CycleStart(Utc(2026, 1, 1), 1) == Utc(2026, 1, 1), "first of month");
        const string first = "{\"data\":[{\"results\":[{\"amount\":{\"value\":1.165,\"currency\":\"usd\"}},{\"amount\":{\"value\":0.025,\"currency\":\"usd\"}}]}],\"has_more\":true,\"next_page\":\"more\"}";
        const string second = "{\"data\":[{\"results\":[]},{\"results\":[{\"amount\":{\"value\":2.01,\"currency\":\"usd\"}}]}],\"has_more\":false}";
        var calls = new List<string>();
        decimal total = ApiCosts.SumPages(delegate(string page) {
            calls.Add(page);
            return page == null ? first : second;
        });
        Require(calls.Count == 2 && calls[1] == "more" && total == 3.2m && ApiCosts.Remaining(150m, total) == "US$146.80", "sum across days and pages before rounding");
        Require(ApiCosts.SumPages(p => "{\"data\":[],\"has_more\":false}") == 0, "successful empty period");
        Require(ApiCosts.Remaining(5m, 9m) == "US$0.00", "exhausted grant");
        Require(ApiCosts.Remaining(5m, -2m) == "US$5.00", "adjustment cannot exceed grant");
        Require(ApiCosts.Remaining(5m, Decimal.MinValue) == "US$5.00", "large adjustment still displays safely");
        CheckGrantRollover();
        foreach (string broken in new[] { "{}", first, second.Replace("usd", "eur"), second.Replace("2.01", "null"), second.Replace("2.01", "\"2.01\""), first.Replace("\"more\"", "null") })
        {
            bool rejected = false;
            try { ApiCosts.SumPages(p => p == null ? first : broken); }
            catch (InvalidDataException) { rejected = true; }
            Require(rejected, "incomplete or non-USD read cannot publish a partial balance");
        }
        Console.WriteLine("PASS API grant confirmation, dashboard balance, billing cycles and full paginated USD costs");
    }

    private static void CheckGrantRollover()
    {
        DateTime previousCycle = Utc(2025, 10, 30);
        DateTime newCycle = Utc(2025, 11, 30);
        var settings = new ApiBudgetSettings { MonthlyUsd = 200m, RenewalDayUtc = 30, ProtectedKey = "fixture" };
        using (var reader = new ApiBudgetReader())
        {
            reader.Configure(settings);
            Require(!settings.CanEstimate(newCycle) && reader.Display(newCycle) == "待核对到账",
                "upgraded settings do not treat a zero cost period as a funded grant");
            settings.CheckedAtUnix = ApiCosts.Unix(previousCycle);
            Require(settings.CanEstimate(previousCycle) && !settings.CanEstimate(newCycle) &&
                reader.Display(newCycle) == "待核对到账", "a grant confirmation expires at rollover");
            settings.CheckedAtUnix = ApiCosts.Unix(newCycle);
            settings.CheckedBalanceUsd = -12.34m;
            Require(!settings.CanEstimate(newCycle) && reader.Display(newCycle) == "-US$12.34（账单 11-30 08:00）",
                "a dated negative dashboard balance takes precedence over the estimate");
            settings.CheckedBalanceUsd = 0m;
            Require(reader.Display(newCycle) == "US$0.00（账单 11-30 08:00）", "a recorded zero is shown as a balance");
            Require(reader.Display(newCycle.AddMonths(1)) == "待核对到账", "dashboard snapshot does not carry into the next cycle");
        }
    }
}
