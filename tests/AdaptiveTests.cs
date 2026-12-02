using System;
using System.Collections.Generic;
using System.IO;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using AcerBatteryControl;

static partial class ReviewTests
{
    sealed class AdaptiveRig
    {
        public readonly FakeHardware Device = new FakeHardware();
        public readonly Config Config;
        public readonly Engine Engine;
        public DateTime Now = new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);
        public long Milliseconds;

        public AdaptiveRig(Config config)
        {
            Config = config;
            Engine = new Engine(config, Device, new FakeGuards(), delegate { },
                delegate { return Milliseconds; }, delegate { return Now; });
        }

        public void Advance(int seconds)
        {
            Now = Now.AddSeconds(seconds);
            Milliseconds += seconds * 1000L;
        }

        public IpcResult Snapshot(bool cached)
        {
            return Ipc.ParseResponse(cached ? Ipc.CachedStatus : "STATUS", "OK\n" + Engine.Snapshot(cached));
        }
    }

    static void AdaptiveTests()
    {
        int[] expected = { 30, 45, 60, 90, 120, 180 };
        for (int i = 1; i < expected.Length; i++)
        {
            TimeSpan boundary = TimeSpan.FromDays(i + 2);
            Check("interval immediately before and at day " + (i + 2),
                PeriodicCheck.Minutes(boundary - TimeSpan.FromTicks(1)) == expected[i - 1]
                && PeriodicCheck.Minutes(boundary) == expected[i]);
        }
        Check("interval at install and beyond the cap", PeriodicCheck.Minutes(TimeSpan.Zero) == 30
            && PeriodicCheck.Minutes(TimeSpan.FromDays(800)) == 180);
        ClockPersistenceTests();
        ClockResetTests();
        CachedSnapshotTests();
        TrayCompatibilityTests();
        ScheduleTests();
    }

    static void ClockPersistenceTests()
    {
        // The temporary journal has the same required recovery keys as a legacy installation.
        const string legacy = "limit=off\ncalibrating=0\nsaved_lid_action=-1\n";
        foreach (string key in new string[] { "", "bad", "2026-12-01", "2026-12-01T10:00:00", "2027-01-01T00:00:00Z" })
        {
            File.WriteAllText(Paths.ConfigFile, legacy + (key == "" ? "" : "stable_since_utc=" + key + "\n"), Encoding.UTF8);
            var r = new AdaptiveRig(Config.Load());
            r.Engine.Startup();
            Config saved = Config.Load();
            string problem;
            string reason = key == "" ? "missing stable_since_utc" : key.StartsWith("2027") ? "in the future" : "invalid stable_since_utc";
            Check("startup initializes missing, invalid or future stability clock [" + key + "]",
                saved.StableSinceUtc == r.Now && saved.StableSinceUtc.Value.Kind == DateTimeKind.Utc
                && r.Engine.PeriodicMinutes() == 30 && !saved.LimitDesired && Config.LoadStrict(out problem) != null
                && File.ReadAllText(Paths.ConfigFile).Contains("stable_since_utc=" + r.Now.ToString("o", Util.Inv))
                && Log.Tail(3).Contains(reason));
        }

        var restart = new AdaptiveRig(Config.Load());
        DateTime initial = restart.Now;
        restart.Advance(3 * 86400);
        restart.Engine.Startup();
        Check("restart retains UTC origin and selects current interval", restart.Config.StableSinceUtc == initial
            && restart.Engine.PeriodicMinutes() == 45 && Config.Load().StableSinceUtc == initial);
        restart.Advance(86400);
        int logLength = File.ReadAllText(Paths.LogFile).Length;
        bool changed = restart.Engine.PeriodicMinutes() == 60;
        restart.Advance(600);
        restart.Engine.PeriodicMinutes();
        string added = File.ReadAllText(Paths.LogFile).Substring(logLength).Trim();
        Check("scheduling recomputes and logs only interval changes", changed && added.Split('\n').Length == 1
            && added.Contains("periodic check every 60 min (limit stable for 4 days)"));
        restart.Now = initial.AddDays(-1);
        Check("clock rollback starts and persists a new observation period",
            restart.Engine.PeriodicMinutes() == 30 && Config.Load().StableSinceUtc == restart.Now);
        restart.Advance(8 * 86400);
        restart.Engine.Enforce("periodic"); // Saved target is off, the firmware fake starts with the limit on.
        Check("automatic correction persists its new origin for restart", Config.Load().StableSinceUtc == restart.Now
            && restart.Device.Writes.Count == 1 && !restart.Device.Current.HealthOn);
        restart.Engine.StartCalibration();
        restart.Advance(260);
        restart.Engine.StopCalibration();
        Check("confirmed stop persists the clock with the calibration journal",
            Config.Load().StableSinceUtc == restart.Now && !Config.Load().Calibrating);
    }

    static void ClockResetTests()
    {
        var c = new FakeConfig();
        var r = new AdaptiveRig(c);
        DateTime initial = r.Now.AddDays(-8);
        c.StableSinceUtc = initial;
        r.Engine.SetLimit(false);
        Check("changing the desired limit preserves stability", !r.Device.Current.HealthOn
            && c.StableSinceUtc == initial && r.Engine.PeriodicMinutes() == 180);
        r.Device.Current = Status(true, false);
        r.Device.Reads.Enqueue(Status(true, false));
        r.Device.Reads.Enqueue(Status(false, false));
        Check("inconsistent reads do not reset stability", r.Engine.Enforce("power")
            && c.StableSinceUtc == initial && r.Device.Writes.Count == 1);
        r.Device.Current = Status(true, false);
        r.Device.Reads.Enqueue(r.Device.Current);
        r.Device.Reads.Enqueue(r.Device.Current);
        r.Device.Reads.Enqueue(r.Device.Current);
        Check("failed correction readback preserves the clock", r.Engine.Enforce("retry") && c.StableSinceUtc == initial);
        c.FailSave = true;
        r.Engine.Enforce("retry");
        int saves = c.Saves;
        c.FailSave = false;
        r.Advance(60);
        r.Engine.Enforce("periodic");
        Check("confirmed automatic correction resets once and retries a failed clock save",
            !r.Device.Current.HealthOn && c.StableSinceUtc == r.Now.AddSeconds(-60) && c.Saves == saves + 1
            && r.Engine.PeriodicMinutes() == 30);

        c.StableSinceUtc = initial;
        r.Engine.StartCalibration();
        Check("calibration start preserves stability", c.StableSinceUtc == initial && c.Calibrating);
        r.Engine.StopCalibration();
        Check("confirmed manual stop resets stability", !c.Calibrating && c.StableSinceUtc == r.Now);
        r.Advance(3600);
        r.Engine.StopCalibration();
        Check("stop while already inactive preserves stability", c.StableSinceUtc == r.Now.AddHours(-1));
        c.Calibrating = true;
        r.Engine.Enforce("calibration");
        Check("confirmed natural calibration end resets stability", !c.Calibrating && c.StableSinceUtc == r.Now);
        r.Advance(60);
        c.Calibrating = true;
        r.Engine.StartCalibration();
        Check("a new start recognizes a previously ended calibration", c.Calibrating && c.StableSinceUtc == r.Now);
    }

    static void CachedSnapshotTests()
    {
        var c = new FakeConfig();
        var r = new AdaptiveRig(c);
        c.StableSinceUtc = r.Now.AddDays(-3);
        IpcResult cold = r.Snapshot(true);
        Check("cold icon uses Windows telemetry only", cold.Get("fw_valid") == "0" && cold.Get("fw_age_s") == ""
            && cold.Get("voltage_mv") == "15000" && cold.Get("temp_c") == "" && c.Saves == 0
            && r.Device.ReadCount == 0 && r.Device.SensorReads == 0 && r.Device.StandardReads == 1);
        r.Engine.Enforce("startup");
        r.Advance(120);
        IpcResult warm = r.Snapshot(true);
        Check("cached firmware state and age come from enforcement", warm.Get("fw_valid") == "1"
            && warm.Get("health_on") == "1" && warm.Get("fw_age_s") == "120" && r.Device.ReadCount == 1
            && r.Device.SensorReads == 0 && r.Device.StandardReads == 2);
        IpcResult live = r.Snapshot(false);
        Check("opening the panel refreshes firmware even with a warm Windows cache", live.Get("fw_age_s") == "0"
            && live.Get("temp_c") == "24.5" && r.Device.ReadCount == 2 && r.Device.SensorReads == 1 && r.Device.StandardReads == 2);
        r.Advance(10); r.Snapshot(false);
        Check("live state cache includes ten seconds", r.Device.ReadCount == 2 && r.Device.SensorReads == 1);
        r.Advance(1); r.Snapshot(false);
        Check("live state expires after ten seconds", r.Device.ReadCount == 3 && r.Device.SensorReads == 1);
        r.Advance(4); r.Snapshot(false);
        Check("live sensor cache expires at fifteen seconds", r.Device.ReadCount == 3 && r.Device.SensorReads == 2);
        r.Advance(10800); warm = r.Snapshot(true);
        Check("cached and live snapshots expose the same keys", new HashSet<string>(warm.Data.Keys).SetEquals(live.Data.Keys));
        Check("icon retains old firmware fields without refreshing sensors", warm.Get("fw_age_s") == "10804"
            && warm.Get("temp_c") == "24.5" && r.Device.ReadCount == 3 && r.Device.SensorReads == 2 && r.Device.Writes.Count == 0);
        Check("panel and CLI share periodic row", StatusView.Values(warm)[Array.IndexOf(StatusView.Labels, "Periodic check")]
            == "every 45 min (limit stable for 3 days)");
        r.Device.Current = new HealthStatus();
        r.Snapshot(false);
        warm = r.Snapshot(true);
        Check("failed live read keeps the age of the last valid firmware state",
            warm.Get("fw_valid") == "0" && warm.Get("fw_age_s") == "10804");
    }

    static void TrayCompatibilityTests()
    {
        foreach (string reply in new string[] { "OK\nfw_valid=0\n", "ERR Unknown command: STATUS CACHED",
            "ERR Unknown command: STATUS CACHED\n", "ERR Unknown command: STATUS CACHE",
            "Unknown command: STATUS CACHED\n", "ERR Service stopping\n", "" })
        {
            var commands = new List<string>();
            IpcResult r = TrayContext.PollStatus(false, delegate(string command, int timeout)
            {
                commands.Add(command);
                if (reply == "") return new IpcResult { Unreachable = true };
                return Ipc.ParseResponse(command, command == "STATUS" ? "OK\nversion=2.2.0\n" : reply);
            });
            bool legacy = reply == "ERR Unknown command: STATUS CACHED" || reply == "ERR Unknown command: STATUS CACHED\n";
            Check("icon fallback for reply [" + reply.TrimEnd().Replace('\n', ' ') + "]", commands[0] == Ipc.CachedStatus
                && (legacy ? commands.Count == 2 && commands[1] == "STATUS" && r.Ok : commands.Count == 1));
        }
        string sent = null;
        TrayContext.PollStatus(true, delegate(string command, int timeout) { sent = command; return new IpcResult(); });
        Check("visible panel always requests live status", sent == "STATUS");
    }

    sealed class TestBatteryService : BatteryService
    {
        public void PowerEvent(PowerBroadcastStatus status) { OnPowerEvent(status); }
    }

    static void ScheduleTests()
    {
        var c = new FakeConfig();
        var r = new AdaptiveRig(c);
        c.StableSinceUtc = r.Now.AddDays(-8);
        var deadlines = new CheckDeadlines();
        int requests = 0;
        using (var service = new TestBatteryService())
        {
            service.StartChecks(r.Engine, delegate(int seconds, string reason)
            {
                if (reason == "status") requests++;
                deadlines.Request(r.Milliseconds, seconds, reason);
            });
            Check("startup first check after twenty seconds", deadlines.Delay(0) == 20000);
            r.Device.Current = Status(false, false);
            r.Snapshot(false);
            Check("live mismatch only queues a five-second check", requests == 1 && deadlines.Delay(0) == 5000
                && r.Device.Writes.Count == 0 && c.StableSinceUtc == r.Now.AddDays(-8));
            r.Advance(5);
            string origin = deadlines.TakeDue(r.Milliseconds);
            service.AfterCheck(origin, r.Engine.Enforce(origin));
            Check("scheduled live correction uses confirmation and readback and preserves boot deadline", origin == "status"
                && r.Device.ReadsAtWrite == 3 && r.Device.ReadCount == 4 && r.Device.Writes.Count == 1
                && c.StableSinceUtc == r.Now && deadlines.Delay(r.Milliseconds) == 15000);
            r.Advance(15);
            foreach (int delay in new int[] { 100, 180, 300, 1800 })
            {
                origin = deadlines.TakeDue(r.Milliseconds);
                service.AfterCheck(origin, false);
                Check("startup sequence after " + origin, origin.StartsWith("startup") && deadlines.Delay(r.Milliseconds) == delay * 1000);
                if (delay != 1800) r.Advance(delay);
            }
            service.PowerEvent(PowerBroadcastStatus.ResumeAutomatic);
            Check("resume preempts periodic after twenty seconds", deadlines.Delay(r.Milliseconds) == 20000);
            service.PowerEvent(PowerBroadcastStatus.PowerStatusChange);
            Check("power preempts resume after five seconds", deadlines.Delay(r.Milliseconds) == 5000
                && SpinWait.SpinUntil(delegate { return Volatile.Read(ref r.Device.SensorReads) >= 2; }, 2000));
            r.Advance(5);
            origin = deadlines.TakeDue(r.Milliseconds);
            service.AfterCheck(origin, true);
            Check("firmware retry after sixty seconds", origin == "power" && deadlines.Delay(r.Milliseconds) == 60000);
            r.Advance(60);
            origin = deadlines.TakeDue(r.Milliseconds);
            c.Calibrating = true;
            service.AfterCheck(origin, false);
            Check("normal calibration after sixty seconds", origin == "retry" && deadlines.Delay(r.Milliseconds) == 60000);
            r.Device.Current = Status(true, true);
            r.Engine.Enforce("calibration"); // Unknown charge selects fast polling.
            service.AfterCheck("calibration", true);
            Check("fast calibration retry after fifteen seconds", deadlines.Delay(r.Milliseconds) == 15000);
            r.Advance(15);
            deadlines.TakeDue(r.Milliseconds);
            r.Engine.SetLimit(false);
            Check("command uses current calibration cadence", deadlines.Delay(r.Milliseconds) == 15000);
        }

        r = new AdaptiveRig(new FakeConfig());
        r.Device.Current = Status(false, false);
        requests = 0;
        r.Engine.EarlierCheckRequested += delegate { requests++; };
        r.Snapshot(false);
        r.Advance(59); r.Snapshot(false);
        Check("second fresh mismatch inside one minute is throttled", requests == 1 && r.Device.ReadCount == 2);
        r.Advance(1); r.Snapshot(true);
        Check("cached mismatch never schedules a check", requests == 1);
        r.Snapshot(false);
        Check("live status at exactly one minute can request another check", requests == 2
            && r.Device.ReadCount == 2 && r.Device.Writes.Count == 0);
        foreach (HealthStatus state in new HealthStatus[] { new HealthStatus(), Status(false, true),
            new HealthStatus { Valid = true }, Status(true, false) })
        {
            r.Device.Current = state;
            r.Advance(60); r.Snapshot(false);
        }
        r.Config.Calibrating = true;
        r.Device.Current = Status(false, false);
        r.Advance(60); r.Snapshot(false);
        Check("invalid, calibrating, unsupported and matching states do not request work", requests == 2);

        deadlines = new CheckDeadlines();
        deadlines.Request(0, 5, "power");
        deadlines.Request(3000, 5, "status");
        Check("earlier power event also satisfies a pending live request", deadlines.TakeDue(5000) == "power"
            && deadlines.Delay(5000) == Timeout.Infinite);
        deadlines.Request(0, 20, "resume");
        deadlines.Request(15000, 5, "status");
        Check("equal deadlines run the original event once", deadlines.TakeDue(20000) == "resume"
            && deadlines.Delay(20000) == Timeout.Infinite);
        deadlines.Request(0, 20, "startup");
        deadlines.Request(10000, 5, "status");
        Check("a delayed timer coalesces two due checks", deadlines.TakeDue(21000) == "startup"
            && deadlines.Delay(21000) == Timeout.Infinite);
    }
}
