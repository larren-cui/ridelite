using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RideLite;

public record Segment(int Seconds, double From, double To, bool Relative, int? Rpm)
{
    public int Watts(int position, int ftp, int intensity)
    {
        var progress = Math.Clamp(position / (double)Math.Max(1, Seconds - 1), 0, 1);
        var value = From + progress * (To - From);
        return checked((int)Math.Round(value * (Relative ? ftp / 100.0 : 1) * intensity / 100, MidpointRounding.AwayFromZero));
    }
}

public record Course(string Id, string Title, int Ftp, Segment[] Steps)
{
    public override string ToString() => Title;
    public static Course Demo => new("demo", "设备验证 · 3 分钟", 200, [
        new(45, 60, 60, false, 75), new(45, 80, 80, false, 80),
        new(45, 80, 100, false, 85), new(45, 60, 60, false, 75)]);
}

public static class Calendar
{
    static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };

    public static async Task<string> Download(string athlete, string key)
    {
        var monday = DateTime.Today.AddDays(-((int)DateTime.Today.DayOfWeek + 6) % 7);
        var url = $"https://intervals.icu/api/v1/athlete/{Uri.EscapeDataString(athlete.Trim())}/events?oldest={monday.AddDays(-7):yyyy-MM-dd}&newest={monday.AddDays(20):yyyy-MM-dd}&category=WORKOUT&resolve=true";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("API_KEY:" + key.Trim())));
        using var response = await Client.SendAsync(request);
        if (!response.IsSuccessStatusCode) throw new IOException($"日历 HTTP {(int)response.StatusCode}，请检查账号和 API Key");
        return await response.Content.ReadAsStringAsync();
    }

    public static List<Course> Parse(string json, out int skipped)
    {
        skipped = 0;
        var lessons = new Dictionary<string, Course>();
        foreach (var item in JsonNode.Parse(json)!.AsArray().OfType<JsonObject>())
        {
            if (item["type"]?.ToString() is not ("Ride" or "VirtualRide" or "IndoorRide" or "MountainBikeRide" or "GravelRide")) continue;
            try
            {
                var doc = item["workout_doc"]?.AsObject() ?? throw new FormatException();
                var steps = new List<Segment>();
                Expand(doc["steps"]!.AsArray(), steps, 0);
                var ftp = doc["ftp"]?.GetValue<int>() ?? 0;
                if (steps.Count == 0 || steps.Sum(step => step.Seconds) > 86400 || (steps.Any(step => step.Relative) && ftp <= 0)) throw new FormatException();
                var id = item["id"]!.ToString();
                lessons[id] = new(id, item["start_date_local"]!.ToString()[..10] + "  " + item["name"], ftp, steps.ToArray());
            }
            catch (Exception error) when (error is FormatException or InvalidOperationException or NullReferenceException or ArgumentException or OverflowException or JsonException) { skipped++; }
        }
        return lessons.Values.OrderBy(course => course.Title).ToList();
    }

    static void Expand(JsonArray array, List<Segment> result, int depth)
    {
        if (depth > 6 || array.Count == 0) throw new FormatException();
        foreach (var node in array)
        {
            if (node!["steps"] is JsonArray nested && nested.Count > 0)
            {
                var reps = node["reps"]?.GetValue<int>() ?? 1;
                if (reps is < 1 or > 500) throw new FormatException();
                for (int index = 0; index < reps; index++) Expand(nested, result, depth + 1);
                continue;
            }
            var duration = node["duration"]!.GetValue<int>();
            var target = node["power"] ?? node["_power"] ?? throw new FormatException();
            var units = target["units"]?.ToString().ToLowerInvariant();
            if (duration is < 1 or > 86400 || result.Count >= 4096 || units is not ("%ftp" or "w" or "watts" or "watt" or null)) throw new FormatException();
            if (units == null && node["power"] != null) target = node["_power"] ?? throw new FormatException();
            var ramp = node["ramp"]?.GetValue<bool>() == true;
            double Level(string key) => target[key]?.GetValue<double>() ?? throw new FormatException();
            var start = ramp ? Level("start") : target["value"] != null ? Level("value") : (Level("start") + Level("end")) / 2;
            var end = ramp ? Level("end") : start;
            if (!(start > 0 && end > 0 && start <= 2000 && end <= 2000)) throw new FormatException();
            result.Add(new(duration, start, end, units == "%ftp", node["cadence"]?["value"]?.GetValue<int>()));
        }
    }
}

public record Reading(int Watts, int Rpm, int? Pulse);
public record Frame(long Time, int Lap, Reading Data, float Distance, float Speed);

public class Session
{
    public Course Course { get; set; } = Course.Demo;
    public bool Simulated { get; set; }
    public int Ftp { get; set; }
    public int Intensity { get; set; } = 100;
    public int Index { get; set; }
    public int Offset { get; set; }
    public int Elapsed { get; set; }
    public int Lap { get; set; }
    public float Distance { get; set; }
    public long Work { get; set; }
    public bool Finished => Index >= Course.Steps.Length;
    public int Target => Finished ? 0 : Course.Steps[Index].Watts(Offset, Ftp, Intensity);
    public int Remaining => Finished ? 0 : Course.Steps.Skip(Index).Sum(step => step.Seconds) - Offset;
    public bool Move(int delta)
    {
        if (Index + delta < 0 || Index + delta >= Course.Steps.Length) return false;
        Index += delta;
        Offset = 0;
        Lap++;
        return true;
    }

    public Frame Tick(long timestamp, Reading data)
    {
        if (Finished) throw new InvalidOperationException();
        double low = 0, high = 40;
        for (int iteration = 0; iteration < 16; iteration++)
        {
            var speed = (low + high) / 2;
            if ((3.3 + 0.196 * speed * speed) * speed < data.Watts * 0.97) low = speed;
            else high = speed;
        }
        Distance += (float)low;
        Work += data.Watts;
        Elapsed++;
        var frame = new Frame(timestamp, Lap, data, Distance, (float)low);
        if (++Offset == Course.Steps[Index].Seconds) { Index++; Offset = 0; Lap++; }
        return frame;
    }
}
