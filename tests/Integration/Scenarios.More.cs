using System.Diagnostics;
using LogLens.Models;
using LogLens.Services;
using LogLens.ViewModels;

namespace LogLens.Integration;

internal static partial class Program
{
    // =====================================================================================

    private static void RulesAndPresets()
    {
        using var tmp = new TempDir();
        var piped = tmp.PathOf("logs/piped.log");
        var plain = tmp.PathOf("logs/plain.log");
        var json = tmp.PathOf("logs/json.log");

        Log.Append(piped,
            Log.At(0, "INFO", "payment accepted"),
            Log.At(1, "ERROR", "payment declined"),
            Log.At(2, "ERROR", "inventory unreachable"),
            Log.At(3, "WARN", "retrying"),
            Log.At(4, "INFO", "done"));

        // No level column: only the keyword tier can classify these.
        Log.Append(plain,
            "2026-08-14 09:00:01 ERROR something broke",
            "2026-08-14 09:00:02 INFO all quiet",
            "2026-08-14 09:00:03 WARN disk at 91%",
            "2026-08-14 09:00:04 FATAL giving up");

        Log.Append(json,
            """{"time":"2026-08-14T12:52:40.05-06:00","level":"Error","logger":"Acme.Payments","message":"Timeout"}""",
            """{"time":"2026-08-14T12:52:40.08-06:00","level":"Fatal","logger":"Acme.Jobs","message":"Down"}""",
            """{"time":"2026-08-14T12:52:40.09-06:00","level":"Info","logger":"Acme.Jobs","message":"Recovered from a transient error"}""",
            """{"time":"2026-08-14T12:52:40.10-06:00","level":"Warn","logger":"Acme.Cache","message":"Slow"}""");

        using var shell = new Shell(tmp.Root, ws =>
        {
            ws.Views[0].Sources.Add(new LogSource { Path = piped });
            ws.Views[0].Sources.Add(new LogSource { Path = plain });
            ws.Views[0].Sources.Add(new LogSource { Path = json });
            ws.Views[1].Sources.Add(new LogSource { Path = piped });   // Test watches the same file
        });

        var dev = shell.View("Dev");
        var test = shell.View("Test");
        LogTab Tab(ViewVm v, string name) => v.FileTabs.First(t => t.Header == name);
        var pipedDev = Tab(dev, "piped.log");
        var plainDev = Tab(dev, "plain.log");
        var jsonDev = Tab(dev, "json.log");
        var pipedTest = Tab(test, "piped.log");

        Check(shell.Wait(() => pipedDev.TotalLines == 5 && plainDev.TotalLines == 4 && jsonDev.TotalLines == 4 && pipedTest.TotalLines == 5),
            "a workspace's files are all tailing after start");

        Eq(pipedDev.ErrorCount, 2, "default rules read the level field");
        Check(plainDev.ErrorCount == 1 && plainDev.FatalCount == 1 && plainDev.WarnCount == 1 && plainDev.InfoCount == 1,
            "default rules fall back to keywords when there is no level field",
            $"E{plainDev.ErrorCount} F{plainDev.FatalCount} W{plainDev.WarnCount} I{plainDev.InfoCount}");

        // ---- a global rule, first match wins -----------------------------------------
        var payments = new HighlightRule { Name = "Payments", Pattern = "payment", IsRegex = false, Foreground = "#00FF00" };
        shell.Vm.GlobalRules.Insert(0, payments);
        shell.Vm.ReapplyRulesEverywhere();

        Eq(LineWith(pipedDev, "payment declined").Rule?.Name, "Payments", "a new rule recolours lines already on screen");
        Eq(LineWith(pipedDev, "payment declined").Foreground, "#00FF00", "…with the rule's colour");
        Eq(pipedDev.ErrorCount, 1, "first match wins: a rule above ERROR claims the line and its severity");
        Eq(LineWith(pipedTest, "payment declined").Rule?.Name, "Payments", "a global rule applies in every view");
        Check(shell.Vm.Dirty, "editing rules marks the workspace unsaved");

        payments.Enabled = false;
        shell.Vm.ReapplyRulesEverywhere();
        Eq(pipedDev.ErrorCount, 2, "disabling a rule hands the line back to the rules below");

        shell.Vm.GlobalRules.Remove(payments);
        shell.Vm.GlobalRules.Add(payments);          // now below every default rule
        payments.Enabled = true;
        shell.Vm.ReapplyRulesEverywhere();
        Eq(LineWith(pipedDev, "payment declined").Severity, Severity.Error, "moved below ERROR, the rule no longer claims an error line");
        shell.Vm.GlobalRules.Remove(payments);

        // ---- a rule for one view only ------------------------------------------------
        dev.Def.Rules.Add(new HighlightRule { Name = "Dev only", Pattern = "inventory", IsRegex = false, Background = "#222244", Severity = Severity.Warn });
        dev.ReapplyRules();
        Eq(LineWith(pipedDev, "inventory").Rule?.Name, "Dev only", "a view's own rule outranks the global ones");
        Eq(LineWith(pipedDev, "inventory").Background, "#222244", "…and paints its background");
        Eq(LineWith(pipedTest, "inventory").Rule?.Name, "Error (level field)", "…and leaves other views alone");
        Check(pipedDev.WarnCount == 2 && pipedDev.ErrorCount == 1, "a rule's severity drives the counters",
            $"W{pipedDev.WarnCount} E{pipedDev.ErrorCount}");
        Eq(dev.ErrorTotal, pipedDev.ErrorCount + plainDev.ErrorCount + plainDev.FatalCount + jsonDev.ErrorCount + jsonDev.FatalCount,
            "…and the view's badge");
        dev.Def.Rules.Clear();
        dev.ReapplyRules();

        // ---- a broken rule is inert --------------------------------------------------
        var broken = new HighlightRule { Name = "Broken", Pattern = "([", IsRegex = true, Severity = Severity.Fatal };
        shell.Vm.GlobalRules.Insert(0, broken);
        shell.Vm.ReapplyRulesEverywhere();
        Check(broken.CompileError is { Length: > 0 }, "a rule with a broken regular expression reports the error", broken.CompileError ?? "(null)");
        Eq(pipedDev.ErrorCount, 2, "…and matches nothing instead of breaking classification");
        shell.Vm.GlobalRules.Remove(broken);

        // ---- presets (the Rules window replaces the list with the preset) ------------
        void LoadPreset(string startsWith)
        {
            var preset = RulePresets.All.First(p => p.Name.StartsWith(startsWith, StringComparison.Ordinal));
            shell.Vm.GlobalRules.Clear();
            shell.Vm.GlobalRules.AddRange(preset.Build());
            shell.Vm.ReapplyRulesEverywhere();
        }

        Eq(RulePresets.All.Count, 4, "four rule presets are offered");

        LoadPreset("NLog / log4net");
        Eq(pipedDev.ErrorCount, 2, "the NLog preset classifies by the level field");
        Check(plainDev.ErrorCount == 0 && plainDev.FatalCount == 0,
            "…and no longer lets a keyword in the text set the severity", $"E{plainDev.ErrorCount} F{plainDev.FatalCount}");

        LoadPreset("NLog JsonLayout");
        Check(jsonDev.ErrorCount == 1 && jsonDev.FatalCount == 1 && jsonDev.WarnCount == 1 && jsonDev.InfoCount == 1,
            "the JsonLayout preset reads the \"level\" property, not the message",
            $"E{jsonDev.ErrorCount} F{jsonDev.FatalCount} W{jsonDev.WarnCount} I{jsonDev.InfoCount}");

        LoadPreset("Severity keywords");
        Check(pipedDev.ErrorCount == 2 && plainDev.ErrorCount == 1, "the generic preset restores the defaults");

        // ---- the hint is about loose rules only --------------------------------------
        using var tmp2 = new TempDir();
        var piped2 = tmp2.PathOf("logs/piped.log");
        Log.Append(piped2, Enumerable.Range(0, 20).Select(i => Log.At(i, "INFO", $"line {i}")));
        using var strict = new Shell(tmp2.Root, ws =>
        {
            ws.Rules = RulePresets.All.First(p => p.Name.StartsWith("NLog / log4net")).Build();
            ws.Views[0].Sources.Add(new LogSource { Path = piped2 });
        });
        Check(strict.Wait(() => strict.View("Dev").FileTabs.First().TotalLines == 20), "a workspace on the NLog preset tails as usual");
        Eq(strict.Hints.Count, 0, "…and is not nagged to load the preset it already uses");
    }

    // =====================================================================================

    private static void Alerts()
    {
        using var tmp = new TempDir();
        var prodLog = tmp.PathOf("prod/app.log");
        var devLog = tmp.PathOf("dev/app.log");
        Log.Append(prodLog, Log.At(0, "INFO", "up"));
        Log.Append(devLog, Log.At(0, "INFO", "up"));

        using var shell = new Shell(tmp.Root, ws =>
        {
            ws.Views[0].Sources.Add(new LogSource { Path = devLog });
            ws.Views[2].Sources.Add(new LogSource { Path = prodLog, Name = "prod-api" });
        });
        var prod = shell.View("Prod");
        var dev = shell.View("Dev");
        var prodTab = prod.FileTabs.First();
        var devTab = dev.FileTabs.First();
        Check(shell.Wait(() => prodTab.TotalLines == 1 && devTab.TotalLines == 1), "both views are tailing");
        Check(shell.Alerts.All(x => x.Outcome == AlertOutcome.NothingMatched), "ordinary lines raise no alert");

        int t = 10;

        // One batch per call, deterministically: hold the lines back, then release.
        AlertSeen? After(LogTab tab, string file, params string[] lines)
        {
            int before = shell.Alerts.Count;
            int total = tab.TotalLines;
            tab.Paused = true;
            Log.Append(file, lines);
            shell.Settle(250);
            tab.Paused = false;
            shell.Wait(() => tab.TotalLines == total + lines.Length);
            shell.Settle(50);
            return shell.Alerts.Count > before ? shell.Alerts[^1] : null;
        }

        shell.Foreground = false;   // LogLens is behind another window

        var one = Log.At(t++, "ERROR", "Charge failed for order 4242");
        var a = After(prodTab, prodLog, one);
        Eq(a?.Outcome, AlertOutcome.Alerted, "an error while LogLens is in the background raises an alert");
        Eq(a?.Title, "Prod \u2014 error", "…titled with the view and the level");
        Eq(a?.Body, one, "…carrying the line itself");
        Eq(a?.Tab, "prod-api", "…and naming the tab");

        a = After(prodTab, prodLog, Log.At(t++, "ERROR", "one"), Log.At(t++, "INFO", "noise"), Log.At(t++, "ERROR", "two"), Log.At(t++, "ERROR", "three"));
        Eq(a?.Title, "Prod \u2014 3 new errors", "several errors in one batch are one alert that counts them");

        a = After(prodTab, prodLog, Log.At(t++, "FATAL", "Out of memory"));
        Eq(a?.Title, "Prod \u2014 fatal", "a fatal is announced as a fatal");

        a = After(prodTab, prodLog, Log.At(t++, "INFO", "nothing to see"), Log.At(t++, "WARN", "a little slow"));
        Eq(a?.Outcome, AlertOutcome.NothingMatched, "at the default threshold a warning does not alert");

        // ---- the settings ------------------------------------------------------------
        shell.Vm.Alerts.MinimumSeverity = Severity.Warn;
        a = After(prodTab, prodLog, Log.At(t++, "WARN", "disk at 91%"));
        Eq(a?.Outcome, AlertOutcome.Alerted, "with the threshold lowered to Warn, a warning alerts");
        Eq(a?.Title, "Prod \u2014 warn", "…and is announced as a warning");
        shell.Vm.Alerts.MinimumSeverity = Severity.Error;

        shell.Vm.Alerts.CustomPattern = @"ORA-\d{5}";
        a = After(prodTab, prodLog, Log.At(t++, "INFO", "query returned ORA-01555, retrying"));
        Eq(a?.Outcome, AlertOutcome.Alerted, "'also alert on this pattern' fires at any level");
        Eq(a?.Title, "Prod \u2014 info", "…announced at the line's own level");

        a = After(prodTab, prodLog, "a bare line no rule classifies, ORA-00060", "and another, ORA-00061");
        Eq(a?.Title, "Prod \u2014 2 lines matched your pattern", "a pattern match on unclassified lines is worded as one");
        shell.Vm.Alerts.CustomPattern = "";

        shell.Vm.Alerts.MinimumSeverity = Severity.Fatal;
        a = After(prodTab, prodLog, Log.At(t++, "ERROR", "not bad enough"));
        Eq(a?.Outcome, AlertOutcome.NothingMatched, "with the threshold raised to Fatal, an error does not alert");
        a = After(prodTab, prodLog, Log.At(t++, "FATAL", "bad enough"));
        Eq(a?.Outcome, AlertOutcome.Alerted, "…and a fatal still does");
        shell.Vm.Alerts.MinimumSeverity = Severity.Error;

        prod.Def.AlertsEnabled = false;
        a = After(prodTab, prodLog, Log.At(t++, "ERROR", "muted view"));
        Eq(a?.Outcome, AlertOutcome.ViewMuted, "a view with alerts switched off stays quiet");
        prod.Def.AlertsEnabled = true;

        shell.Foreground = true;
        a = After(prodTab, prodLog, Log.At(t++, "ERROR", "you are looking right at it"));
        Eq(a?.Outcome, AlertOutcome.AppInForeground, "nothing alerts while LogLens is the window in front");
        shell.Vm.Alerts.OnlyWhenUnfocused = false;
        a = After(prodTab, prodLog, Log.At(t++, "ERROR", "unless you ask"));
        Eq(a?.Outcome, AlertOutcome.Alerted, "…unless 'only when unfocused' is switched off");
        shell.Vm.Alerts.OnlyWhenUnfocused = true;
        shell.Foreground = false;

        shell.Vm.Alerts.Enabled = false;
        a = After(prodTab, prodLog, Log.At(t++, "ERROR", "alerts are off"));
        Eq(a?.Outcome, AlertOutcome.Disabled, "switching alerts off silences everything");
        shell.Vm.Alerts.Enabled = true;

        shell.Vm.Alerts.ThrottleSeconds = 60;
        a = After(prodTab, prodLog, Log.At(t++, "ERROR", "storm 1"));
        Eq(a?.Outcome, AlertOutcome.Throttled, "a view that alerted moments ago is throttled");
        a = After(devTab, devLog, Log.At(t++, "ERROR", "dev has its own budget"));
        Eq(a?.Outcome, AlertOutcome.Alerted, "…but the throttle is per view");
        Eq(a?.View, "Dev", "…and the alert names the right view");

        Eq(AlertPolicy.Title("Prod", AlertPolicy.SampleLine(), 1), "Prod \u2014 error", "the 'send a test alert' sample is an error line");
    }

    // =====================================================================================

    private static void IssuesAndJira()
    {
        using var tmp = new TempDir();
        var devLog = tmp.PathOf("dev/app.log");
        var prodLog = tmp.PathOf("prod/app.log");

        // Enough ordinary lines for timestamp detection to settle, as in a real log.
        Log.Append(devLog, Enumerable.Range(0, 130).Select(i => Log.At(i, "INFO", $"request {i}")));
        Log.Append(prodLog, Enumerable.Range(0, 130).Select(i => Log.At(i, "INFO", $"request {i}")));

        string dbPath;
        string hash;

        using (var shell = new Shell(tmp.Root, ws =>
        {
            ws.Views[0].Sources.Add(new LogSource { Path = devLog });
            ws.Views[2].Sources.Add(new LogSource { Path = prodLog });
            ws.Settings.JiraBaseUrl = "https://acme.atlassian.net/";
            ws.Settings.JiraProjectKey = "OPS";
        }))
        {
            dbPath = shell.IssuesDbPath;
            var devTab = shell.View("Dev").FileTabs.First();
            var prodTab = shell.View("Prod").FileTabs.First();
            Check(shell.Wait(() => devTab.TotalLines == 130 && prodTab.TotalLines == 130), "both views are tailing");

            // The same fault five times, differing only in the things that vary per occurrence.
            var devLines = new List<string>();
            for (int i = 0; i < 5; i++)
                devLines.AddRange(Log.ErrorWithTrace(200 + i, $"Charge failed for order {4000 + i} from 10.0.0.{i + 1} after {900 + i * 7} ms"));
            devLines.Add(Log.At(210, "WARN", "Slow response 2100 ms"));
            devLines.Add(Log.At(211, "WARN", "Slow response 3400 ms"));
            devLines.Add(Log.At(212, "FATAL", "Out of memory, shutting down"));
            devLines.Add(Log.At(213, "INFO", "not a problem"));
            Log.Append(devLog, devLines);

            var prodLines = new List<string>();
            for (int i = 0; i < 2; i++)
                prodLines.AddRange(Log.ErrorWithTrace(200 + i, $"Charge failed for order {7000 + i} from 10.9.9.{i + 1} after {1200 + i} ms"));
            Log.Append(prodLog, prodLines);

            Check(shell.Wait(() => devTab.TotalLines == 130 + devLines.Count && prodTab.TotalLines == 130 + prodLines.Count),
                "the problem lines are ingested");
            shell.Issues.Flush();
            var store = shell.Issues.Store;

            Check(File.Exists(dbPath), "the issue database sits beside the workspace");

            var devIssues = store.Query(view: "Dev");
            Eq(devIssues.Count, 3, "repeated problems collapse into distinct issues (one error, one warning, one fatal)");

            var charge = devIssues.FirstOrDefault(i => i.Severity == Severity.Error);
            Check(charge is not null, "the error is one of them");
            if (charge is null) return;
            hash = charge.Hash;

            Eq(charge.Count, 5L, "five occurrences that differ only in ids, addresses and timings are one issue");
            Check(charge.ExceptionType?.Contains("TimeoutException") == true, "the issue knows its exception type", charge.ExceptionType ?? "(null)");
            Check(charge.SampleDetail?.Contains("Gateway.Charge") == true, "the issue keeps a stack trace sample", charge.SampleDetail ?? "(null)");
            Check(charge.Sources.Contains("app.log"), "the issue records which log it came from", charge.Sources);
            Eq(devIssues.First(i => i.Severity == Severity.Warn).Count, 2L, "two warnings that differ only in a number are one issue");

            var prodIssues = store.Query(view: "Prod");
            Check(prodIssues.Count == 1 && prodIssues[0].Hash == hash && prodIssues[0].Count == 2,
                "the same fault in Prod is its own row with its own count",
                $"{prodIssues.Count} row(s), count {prodIssues.FirstOrDefault()?.Count}");
            Eq(string.Join(",", store.DistinctViews().OrderBy(v => v)), "Dev,Prod", "issues are kept per view");

            Eq(store.Query(severity: Severity.Fatal).Count, 1, "issues can be listed by severity");
            Eq(store.Query(search: "Charge failed").Count, 2, "issues can be searched");
            Eq(store.CountsBySeverity(view: "Dev").GetValueOrDefault(Severity.Error), 1, "the severity tally counts issues, not occurrences");

            Log.Append(devLog, Log.ErrorWithTrace(300, "Charge failed for order 4999 from 10.0.0.77 after 15 ms"));
            Check(shell.Wait(() => devTab.TotalLines == 130 + devLines.Count + 4), "a later occurrence is ingested");
            shell.Issues.Flush();
            charge = store.Query(view: "Dev").First(i => i.Hash == hash);
            Eq(charge.Count, 6L, "a later occurrence adds to the same issue");

            // ---- turning an issue into a ticket --------------------------------------
            var s = shell.Vm.Settings;
            Check(JiraTemplate.Summary(charge, s.JiraProjectKey).StartsWith("[ERROR] "), "the ticket summary leads with the severity",
                JiraTemplate.Summary(charge, s.JiraProjectKey));
            var ticket = JiraTemplate.Full(charge, s.JiraProjectKey);
            Check(ticket.Contains("Dev") && ticket.Contains("Gateway.Charge") && ticket.Contains("Charge failed"),
                "the ticket text carries the environment, the sample line and the stack trace");
            Check(JiraTemplate.PlainText(charge).Contains("Occurrences  : 6"), "the plain-text ticket states the occurrence count");
            Check(JiraTemplate.CreateUrl(charge, s.JiraBaseUrl, s.JiraProjectKey)
                      ?.StartsWith("https://acme.atlassian.net/secure/CreateIssueDetails") == true,
                "a Jira base URL gives a 'create issue' link");
            Check(JiraTemplate.CreateUrl(charge, "", "OPS") is null, "…and no base URL gives none");

            store.SetJiraKey(hash, "Dev", "OPS-123");
            store.SetNotes(hash, "Dev", "payments team is on it");
            charge = store.Query(view: "Dev").First(i => i.Hash == hash);
            Check(charge.IsFiled && charge.JiraKey == "OPS-123" && charge.Notes == "payments team is on it",
                "a Jira key and notes can be recorded against an issue");
            Eq(JiraTemplate.BrowseUrl(s.JiraBaseUrl, charge.JiraKey), "https://acme.atlassian.net/browse/OPS-123", "the key links to the ticket");
            Check(!store.Query(view: "Prod")[0].IsFiled, "filing the Dev issue does not file Prod's");
            Check(store.Query(view: "Dev", includeFiled: false).All(i => i.Hash != hash), "filed issues can be hidden");

            var fatal = store.Query(view: "Dev").First(i => i.Severity == Severity.Fatal);
            store.SetIgnored(fatal.Hash, "Dev", true);
            Check(store.Query(view: "Dev").All(i => i.Hash != fatal.Hash), "an ignored issue drops out of the list");
            Check(store.Query(view: "Dev", includeIgnored: true).Any(i => i.Hash == fatal.Hash), "…and can be shown again");
        }

        // ---- the history outlives the session ----------------------------------------
        using (var reopened = new IssueStore(dbPath))
        {
            var charge = reopened.Query(view: "Dev").FirstOrDefault(i => i.Hash == hash);
            Check(charge is { Count: 6, JiraKey: "OPS-123" }, "counts and Jira keys survive closing the app",
                $"count {charge?.Count}, key {charge?.JiraKey}");

            reopened.Delete(hash, "Dev");
            Check(reopened.Query(view: "Dev").All(i => i.Hash != hash) && reopened.Query(view: "Prod").Count == 1,
                "deleting an issue removes that view's row only");
            reopened.Clear();
            Eq(reopened.Query(includeIgnored: true).Count, 0, "the database can be cleared");
        }

        // ---- Track issues off --------------------------------------------------------
        using var tmp2 = new TempDir();
        var quiet = tmp2.PathOf("logs/app.log");
        using var off = new Shell(tmp2.Root, ws =>
        {
            ws.Settings.TrackIssues = false;
            ws.Views[0].Sources.Add(new LogSource { Path = quiet });
        });
        var quietTab = off.View("Dev").FileTabs.First();
        Log.Append(quiet, Log.ErrorWithTrace(0, "Charge failed for order 1"));
        Check(off.Wait(() => quietTab.TotalLines == 4 && quietTab.ErrorCount == 1), "with Track issues off, errors are still shown");
        off.Issues.Flush();
        Eq(off.Issues.Store.Query(includeIgnored: true).Count, 0, "…but nothing is recorded");
    }

    // =====================================================================================

    private static void WorkspaceRoundTrip()
    {
        using var tmp = new TempDir();
        var a = tmp.PathOf("logs/api.log");
        var b = tmp.PathOf("logs/jobs.log");
        var aLines = Enumerable.Range(0, 40).Select(i => Log.At(i, i % 10 == 5 ? "DEBUG" : "INFO", i % 4 == 0 ? $"payment {i} taken" : $"request {i}")).ToList();
        Log.Append(a, aLines);
        Log.Append(b, Enumerable.Range(0, 15).Select(i => Log.At(i, "INFO", $"job {i} noise")));
        int requestLines = aLines.Count(l => l.Contains("request") && !l.Contains("|DEBUG|"));

        using (var first = new Shell(tmp.Root))
        {
            var vm = first.Vm;
            var dev = first.View("Dev");

            dev.Def.Name = "Development";
            Eq(dev.Name, "Development", "a view can be renamed");
            dev.Def.Accent = "#123456";
            dev.Def.AlertsEnabled = false;

            var api = dev.AddSource(new LogSource { Path = a, Name = "api" });
            var jobs = dev.AddSource(new LogSource { Path = b });
            api.Source.ArchivePath = "old-logs";
            dev.Def.ShowMergedTimeline = true;
            dev.Def.Rules.Add(new HighlightRule { Name = "Payments", Pattern = "payment", IsRegex = false, Foreground = "#00FF00" });
            dev.ReapplyRules();
            Check(first.Wait(() => api.TotalLines == 40 && jobs.TotalLines == 15), "the files load");

            api.Filter.Include = "request";
            api.ShowDebug = false;
            api.FollowTail = false;
            dev.Merged!.Filter.Exclude = "noise";
            dev.Merged.Filter.CaseSensitive = true;
            dev.Merged.ShowWarn = false;

            vm.Settings.FontSize = 15;
            vm.Settings.LightTheme = true;
            vm.Settings.WordWrap = true;
            vm.Settings.MaxLines = 5000;
            vm.Settings.JiraBaseUrl = "https://acme.atlassian.net";
            vm.Alerts.MinimumSeverity = Severity.Fatal;
            vm.Alerts.CustomPattern = "ORA-";
            vm.Alerts.SoundName = "Windows Ding.wav";
            vm.Alerts.MacSoundName = "Ping";
            vm.Workspace.WindowWidth = 1234;
            vm.GlobalRules[0].Foreground = "#ABCDEF";

            // ---- managing views ------------------------------------------------------
            var staging = vm.AddView("Staging");
            Eq(vm.SelectedView, staging, "a new view is selected");
            vm.MoveView(staging, -1);
            Eq(string.Join(",", vm.Views.Select(v => v.Name)), "Development,Test,Staging,Prod", "a view can be moved up the sidebar");
            vm.MoveView(staging, -10);
            Eq(vm.Views.IndexOf(staging), 2, "a move past the end is ignored");

            vm.RemoveView(first.View("Test"));
            Eq(string.Join(",", vm.Views.Select(v => v.Name)), "Development,Staging,Prod", "a view can be removed");

            vm.DuplicateView(dev);
            var copy = vm.Views[^1];
            Eq(copy.Name, "Development (copy)", "a view can be duplicated");
            Check(copy.Id != dev.Id && copy.Def.Sources.Count == 2 && copy.Def.Sources[0].Id != dev.Def.Sources[0].Id,
                "the duplicate has its own identity and its own sources");
            Eq(copy.Def.Sources[0].ArchivePath, "old-logs", "…including each source's archive location");
            Check(first.Wait(() => copy.FileTabs.Count() == 2 && copy.FileTabs.First().TotalLines == 40),
                "the duplicate starts tailing straight away");
            Check(copy.Merged is not null && copy.Def.Rules.Count == 1, "…with the same merged timeline and rules");

            vm.SelectedView = staging;
            vm.Save();
        }

        // ---- a second run, as if the app were restarted ------------------------------
        using (var second = new Shell(tmp.Root))
        {
            var vm = second.Vm;
            Eq(string.Join(",", vm.Views.Select(v => v.Name)), "Development,Staging,Prod,Development (copy)",
                "views come back in the saved order");
            Eq(vm.SelectedView?.Name, "Staging", "the view you were on is selected again");
            Check(!vm.Dirty, "a freshly opened workspace is not marked unsaved");

            var dev = second.View("Development");
            Check(dev.Def.Accent == "#123456" && !dev.Def.AlertsEnabled, "a view's colour and alert switch are restored");
            Eq(string.Join(",", dev.Tabs.Select(t => t.Header)), "Merged,api,jobs.log", "its tabs come back, merged timeline first");

            var api = dev.FileTabs.First(t => t.Header == "api");
            Eq(api.Source.ArchivePath, "old-logs", "a tab's archive location is restored");
            Check(api.Filter.Include == "request" && !api.ShowDebug && !api.FollowTail && api.ShowInfo,
                "a tab's filter, chips and follow state are restored");
            Check(second.Wait(() => api.TotalLines == 40), "the restored tab is tailing its file");
            Eq(api.ShownLines, requestLines, "…with the restored filter and chips applied to it");
            Eq(LineWith(api, "payment 4 taken").Rule?.Name, "Payments", "the view's own rules are restored and applied");

            var merged = dev.Merged!;
            Check(merged.Filter.Exclude == "noise" && merged.Filter.CaseSensitive && !merged.ShowWarn,
                "the merged pane's filter and chips are restored");
            Check(second.Wait(() => merged.TotalLines == 55), "the merged timeline refills", $"{merged.TotalLines}");
            Eq(merged.ShownLines, 40, "…with its filter applied");

            var s = vm.Settings;
            Check(s.FontSize == 15 && s.LightTheme && s.WordWrap && s.MaxLines == 5000 && s.JiraBaseUrl == "https://acme.atlassian.net"
                  && s.PollIntervalMs == 50,
                "settings are restored");
            Check(vm.Alerts.MinimumSeverity == Severity.Fatal && vm.Alerts.CustomPattern == "ORA-"
                  && vm.Alerts.SoundName == "Windows Ding.wav" && vm.Alerts.MacSoundName == "Ping",
                "alert settings are restored, Windows and Mac sounds separately");
            Eq(vm.Workspace.WindowWidth, 1234d, "the window size is restored");
            Eq(vm.GlobalRules[0].Foreground, "#ABCDEF", "an edited global rule is restored");
            Eq(vm.GlobalRules.Count, HighlightRule.Defaults().Count, "…without the defaults being re-added");

            // ---- auto-save -----------------------------------------------------------
            api.ShowWarn = false;
            Check(vm.Dirty, "changing a chip marks the workspace unsaved");
            second.AutoSaveTick();
            Check(!vm.Dirty, "auto-save writes it on the next tick");
            Check(!WorkspaceStore.Load(second.WorkspacePath).Views[0].Sources[0].Pane.ShowWarn, "…and the change is in the file");

            vm.Settings.AutoSaveWorkspace = false;
            api.ShowWarn = true;
            second.AutoSaveTick();
            Check(vm.Dirty, "with auto-save off, changes wait for an explicit save");
            Check(!WorkspaceStore.Load(second.WorkspacePath).Views[0].Sources[0].Pane.ShowWarn, "…and the file is untouched");

            // ---- save as / open / new ------------------------------------------------
            var other = tmp.PathOf("elsewhere/team.workspace.json");
            vm.SaveAs(other);
            Check(File.Exists(other) && vm.WorkspacePath == other && vm.Title.Contains("team.workspace"), "Save As writes a second workspace and switches to it", vm.Title);

            vm.NewWorkspace();
            Eq(string.Join(",", vm.Views.Select(v => v.Name)), "Dev,Test,Prod", "New starts over with the default views");
            Check(vm.Views.All(v => !v.Tabs.Any()) && vm.Dirty, "…with no files, unsaved");

            vm.Open(other);
            Eq(vm.Views.Count, 4, "Open loads a workspace from anywhere");
            var reopened = vm.Views[0].FileTabs.First(t => t.Header == "api");
            Check(second.Wait(() => reopened.TotalLines == 40), "…and its files start tailing");
            Check(reopened.ShowWarn && !vm.Settings.AutoSaveWorkspace, "…with the state that was saved into it");
        }

        // ---- a workspace file that is not one ----------------------------------------
        using var tmp2 = new TempDir();
        File.WriteAllText(Path.Combine(tmp2.Root, WorkspaceStore.FileName), "{ this is not json");
        using var broken = new Shell(tmp2.Root);
        Check(broken.Vm.Views.Count == 3 && broken.Messages.Count == 1,
            "a corrupt workspace file is reported and replaced by a fresh one, not a crash", string.Join(" | ", broken.Messages));
    }
}
