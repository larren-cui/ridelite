using Microsoft.Data.Sqlite;
using System.Text.Json;
using Dynastream.Fit;
using FitTime = Dynastream.Fit.DateTime;

namespace RideLite;

public sealed class Journal : IDisposable
{
    readonly SqliteConnection database;

    public Journal(string path)
    {
        database = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        database.Open();
        using var command = database.CreateCommand();
        command.CommandText = """
            PRAGMA synchronous=FULL;
            CREATE TABLE IF NOT EXISTS state (id INTEGER PRIMARY KEY, data TEXT);
            CREATE TABLE IF NOT EXISTS frames (id INTEGER PRIMARY KEY, data TEXT);
            """;
        command.ExecuteNonQuery();
    }

    public void Save(Session session, Frame? frame = null)
    {
        using var transaction = database.BeginTransaction();
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR REPLACE INTO state VALUES(1, $state)";
        command.Parameters.AddWithValue("$state", JsonSerializer.Serialize(session));
        if (frame != null)
        {
            command.CommandText += "; INSERT INTO frames VALUES($id, $frame)";
            command.Parameters.AddWithValue("$id", session.Elapsed);
            command.Parameters.AddWithValue("$frame", JsonSerializer.Serialize(frame));
        }
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public Session? Load()
    {
        using var command = database.CreateCommand();
        command.CommandText = "SELECT data FROM state WHERE id=1";
        return command.ExecuteScalar() is string json ? JsonSerializer.Deserialize<Session>(json) : null;
    }

    public Frame[] Frames()
    {
        using var command = database.CreateCommand();
        command.CommandText = "SELECT data FROM frames ORDER BY id";
        using var reader = command.ExecuteReader();
        var frames = new List<Frame>();
        while (reader.Read()) frames.Add(JsonSerializer.Deserialize<Frame>(reader.GetString(0))!);
        return frames.ToArray();
    }

    public void Clear()
    {
        using var transaction = database.BeginTransaction();
        using var command = database.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM frames; DELETE FROM state";
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public void Dispose() => database.Dispose();
}

public static class ActivityFile
{
    static FitTime Time(long seconds) => new(DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime);

    public static void Export(string path, Frame[] frames)
    {
        if (frames.Length == 0) throw new InvalidOperationException("尚无采样");
        var temp = path + ".partial";
        var start = Time(frames[0].Time - 1);
        var end = Time(frames[^1].Time);
        var elapsed = frames[^1].Time - frames[0].Time + 1;
        using (var stream = System.IO.File.Create(temp))
        {
            var encoder = new Encode(ProtocolVersion.V20);
            encoder.Open(stream);
            var file = new FileIdMesg();
            file.SetType(Dynastream.Fit.File.Activity);
            file.SetManufacturer(Manufacturer.Development);
            file.SetProduct(1);
            file.SetTimeCreated(start);
            encoder.Write(file);
            void Timer(long time, EventType kind)
            {
                var timer = new EventMesg();
                timer.SetTimestamp(Time(time));
                timer.SetEvent(Event.Timer);
                timer.SetEventType(kind);
                encoder.Write(timer);
            }
            long previous = frames[0].Time - 1;
            Timer(previous, EventType.Start);
            ushort count = 0;
            float distance = 0;
            foreach (var group in frames.GroupBy(frame => frame.Lap))
            {
                foreach (var frame in group)
                {
                    if (frame.Time > previous + 1)
                    {
                        Timer(previous, EventType.StopAll);
                        Timer(frame.Time - 1, EventType.Start);
                    }
                    var sample = new RecordMesg();
                    sample.SetTimestamp(Time(frame.Time));
                    sample.SetPower((ushort)frame.Data.Watts);
                    sample.SetCadence((byte)frame.Data.Rpm);
                    if (frame.Data.Pulse is int pulse) sample.SetHeartRate((byte)pulse);
                    sample.SetDistance(frame.Distance);
                    sample.SetSpeed(frame.Speed);
                    encoder.Write(sample);
                    previous = frame.Time;
                }
                var lap = new LapMesg();
                lap.SetMessageIndex(count++);
                lap.SetTimestamp(Time(previous));
                lap.SetStartTime(Time(group.First().Time - 1));
                lap.SetTotalTimerTime(group.Count());
                lap.SetTotalElapsedTime(previous - group.First().Time + 1);
                lap.SetTotalDistance(group.Last().Distance - distance);
                distance = group.Last().Distance;
                lap.SetSport(Sport.Cycling);
                encoder.Write(lap);
            }
            Timer(previous, EventType.StopAll);
            var summary = new SessionMesg();
            summary.SetMessageIndex(0);
            summary.SetTimestamp(end);
            summary.SetStartTime(start);
            summary.SetSport(Sport.Cycling);
            summary.SetSubSport(SubSport.IndoorCycling);
            summary.SetNumLaps(count);
            summary.SetFirstLapIndex(0);
            summary.SetTotalElapsedTime(elapsed);
            summary.SetTotalTimerTime(frames.Length);
            summary.SetTotalDistance(distance);
            summary.SetAvgPower((ushort)frames.Average(frame => frame.Data.Watts));
            encoder.Write(summary);
            var activity = new ActivityMesg();
            activity.SetTimestamp(end);
            activity.SetNumSessions(1);
            activity.SetTotalTimerTime(frames.Length);
            activity.SetType(Activity.Manual);
            encoder.Write(activity);
            encoder.Close();
        }
        using (var stream = System.IO.File.OpenRead(temp))
            if (!new Decode().CheckIntegrity(stream)) throw new IOException("FIT 校验失败，保留断点");
        System.IO.File.Move(temp, path, true);
    }
}
