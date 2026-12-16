using RideLite;
using System.Text.Json;

int passed = 0;
void Check(bool valid, string name)
{
    if (!valid) throw new Exception(name);
    Console.WriteLine("PASS " + name);
    passed++;
}

Check(Protocol.Bike([0x44,0,0,0,180,0,0x2c,1]) == (300,90), "FTMS power and half-rpm");
Check(Protocol.Bike([0x7f,0,10,0,150,0,0,0,1,2,3,0,0,90,0]) == (90,75), "FTMS optional fields");
Check(Protocol.Bike([0x44,0,0]) == (null,null), "truncated frame");
Check(Protocol.Bike([0x40,0,0,0,255,255]).Power == null, "invalid power");
Check(Protocol.Heart([0,118]) == 118 && Protocol.Heart([1,130,0]) == 130 && Protocol.Heart([1,90]) == null, "heart formats");
Check(Protocol.Power(300).SequenceEqual(new byte[]{5,44,1}), "little endian ERG");
try { Protocol.Power(301); throw new Exception("cap"); } catch (ArgumentOutOfRangeException) { Check(true,"ERG ceiling"); }
var fixture = """
[{"type":"Run"},{"type":"Ride"},{"type":"Ride","id":7,"name":"Test","start_date_local":"2026-12-14T00:00:00","workout_doc":{"ftp":200,"steps":[
{"duration":5,"ramp":true,"power":{"start":40,"end":70,"units":"%ftp"},"cadence":{"value":85}},
{"reps":2,"steps":[{"duration":3,"power":{"value":90,"units":"%ftp"}},{"duration":2,"power":{"value":80,"units":"w"}}]}]}}]
""";
var courses = Calendar.Parse(fixture, out int skipped);
var course = courses.Single();
Check(skipped == 1 && course.Steps.Length == 5, "filter, invalid lesson and repeats");
Check(course.Steps[0].Watts(0,200,100) == 80 && course.Steps[0].Watts(4,200,100) == 140, "ramp end points");
Check(course.Steps[1].Watts(0,240,100) == 216 && course.Steps[2].Watts(0,240,100) == 80, "local FTP and absolute power");
var session = new Session { Course = course, Ftp = 200, Simulated = true };
Check(!session.Move(-1) && session.Move(1) && session.Move(-1) && session.Elapsed == 0, "manual navigation");
var directory = Directory.CreateTempSubdirectory();
try
{
    var db = Path.Combine(directory.FullName,"test.db");
    var path = Path.Combine(directory.FullName,"test.fit");
    long stamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 1000;
    using (var first = new Journal(db))
    {
        for (int index = 0; index < 6; index++) first.Save(session,session.Tick(++stamp,new(session.Target,85,null)));
        session.Intensity = 95;
        first.Save(session);
    }
    using var journal = new Journal(db);
    session = journal.Load()!;
    Check(session.Elapsed == 6 && session.Offset == 1 && session.Target == 171 && session.Remaining == 9,"checkpoint resume and intensity");
    stamp += 50;
    while (!session.Finished) journal.Save(session,session.Tick(++stamp,new(session.Target,85,120)));
    var frames = journal.Frames();
    Check(frames.Length == 15 && frames[^1].Time - frames[0].Time == 64 && session.Distance > 0, "pause gap excluded");
    ActivityFile.Export(path,frames);
    var decoder = new Dynastream.Fit.Decode();
    int records = 0, laps = 0, timers = 0;
    decoder.MesgEvent += (_, args) =>
    {
        if (args.mesg.Num == Dynastream.Fit.MesgNum.Record) records++;
        if (args.mesg.Num == Dynastream.Fit.MesgNum.Lap) laps++;
        if (args.mesg.Num == Dynastream.Fit.MesgNum.Event) timers++;
    };
    using (var stream = File.OpenRead(path)) decoder.Read(stream);
    Check(records == 15 && laps == 5 && timers == 4,"FIT round trip: samples, laps and timers");
    journal.Clear();
    Check(journal.Load() == null && journal.Frames().Length == 0,"clear after export");
}
finally { directory.Delete(true); }
if (args.Contains("--calendar"))
{
    var result = Calendar.Parse(await Calendar.Download(Environment.GetEnvironmentVariable("INTERVALS_ATHLETE_ID")!, Environment.GetEnvironmentVariable("INTERVALS_API_KEY")!), out int invalid);
    Console.WriteLine($"Calendar: {result.Count} valid, {invalid} skipped");
    Check(result.Count > 0 && result.All(item => item.Steps.Length > 0), "live calendar");
}
Console.WriteLine($"Passed {passed}");
