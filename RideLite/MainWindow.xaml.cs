using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace RideLite;

public partial class App : Application
{
    readonly Mutex single = new(false, "Local\\RideLite.Trial");
    protected override void OnStartup(StartupEventArgs args)
    {
        try { if (!single.WaitOne(0)) { MessageBox.Show("RideLite 已在运行"); Shutdown(); return; } }
        catch (AbandonedMutexException) { }
        base.OnStartup(args);
    }
}

public partial class MainWindow : Window
{
    readonly string root = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RideLite");
    readonly Journal journal;
    readonly List<Course> courses = [Course.Demo];
    readonly Queue<int> recent = new();
    readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromMilliseconds(250) };
    Radio? bike, heart;
    Session? session;
    bool busy, running, closing, autoPaused;
    long nextTick, lastStamp;
    int sent, stopped;
    string Cache => System.IO.Path.Combine(root, "courses.json");
    Course Selected => session?.Course ?? Lessons.SelectedItem as Course ?? Course.Demo;
    bool Real => bike != null;

    public MainWindow()
    {
        InitializeComponent();
        Directory.CreateDirectory(root);
        journal = new(System.IO.Path.Combine(root, "ride.db"));
        session = journal.Load();
        lastStamp = journal.Frames().LastOrDefault()?.Time ?? 0;
        try { if (File.Exists(Cache)) courses.AddRange(JsonSerializer.Deserialize<Course[]>(File.ReadAllText(Cache))!); }
        catch { Log("课程缓存无效，请重同步"); }
        SelectToday();
        if (session != null) { LocalFtp.Text = session.Ftp.ToString(); Log("发现断点：确认设备后继续，或直接结束并保存。未自动控阻。"); }
        else Log("当前为模拟模式。实骑请先关闭其他骑行软件，唤醒设备后扫描并连接。");
        clock.Tick += async (_, _) => { if (!busy) await Guard(Tick); Render(); };
        clock.Start();
        Closing += async (_, args) =>
        {
            if (closing) return;
            args.Cancel = true;
            if (busy) { Log("正在处理设备请求，请稍后关闭"); return; }
            clock.Stop();
            await Guard(Release);
            heart?.Dispose();
            journal.Dispose();
            closing = true;
            await Dispatcher.InvokeAsync(Close, DispatcherPriority.Background);
        };
        Render();
    }

    void Log(string text)
    {
        Status.Text = text;
        try { File.AppendAllText(System.IO.Path.Combine(root, "diagnostics.log"), $"{DateTime.Now:MM-dd HH:mm:ss} {text}\n"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Status.Text += " · 日志写入失败"; }
    }

    async Task Guard(Func<Task> action)
    {
        if (busy) return;
        busy = true;
        try { await action(); }
        catch (Exception error)
        {
            running = autoPaused = false;
            if (bike?.OwnsControl == true)
            {
                try { if (bike.Connected) await bike.Stop(); } catch { }
                bike.Dispose(); bike = null;
            }
            Log($"已停止 · {error.GetType().Name}: {error.Message}。请确认阻力已解除，必要时断开设备。");
        }
        finally { busy = false; }
    }

    void SelectToday()
    {
        Lessons.ItemsSource = courses.ToArray();
        Lessons.SelectedItem = courses.FirstOrDefault(course => course.Title.StartsWith(DateTime.Today.ToString("yyyy-MM-dd"))) ?? courses[0];
    }

    async void Sync(object sender, RoutedEventArgs args) => await Guard(async () =>
    {
        if (session != null) { Log("结束当前训练后再同步"); return; }
        if (Athlete.Text.Trim().Length == 0 || Secret.Password.Length == 0) { Log("请填写 Athlete ID 和 API Key"); return; }
        Log("正在读取 Intervals.icu…");
        var download = Calendar.Download(Athlete.Text, Secret.Password);
        Secret.Clear();
        var fresh = Calendar.Parse(await download, out var skipped);
        if (fresh.Count == 0 && skipped > 0) { Log("未识别有效功率课程，已保留旧缓存"); return; }
        File.WriteAllText(Cache + ".tmp", JsonSerializer.Serialize(fresh));
        File.Move(Cache + ".tmp", Cache, true);
        courses.Clear(); courses.Add(Course.Demo); courses.AddRange(fresh);
        SelectToday();
        Log($"已同步 {fresh.Count} 节，跳过 {skipped} 节不支持的课程");
    });

    async void Scan(object sender, RoutedEventArgs args) => await Guard(async () =>
    {
        if (running || autoPaused) { Log("请手动暂停后再扫描"); return; }
        Log("扫描中，请保持设备唤醒…");
        var list = await Radio.Scan();
        Trainer.ItemsSource = Strap.ItemsSource = list;
        Log($"发现 {list.Length} 个广播设备，请分别选择设备并连接");
    });

    async void ConnectBike(object sender, RoutedEventArgs args) => await Connect(false);
    async void ConnectHeart(object sender, RoutedEventArgs args) => await Connect(true);
    Task Connect(bool isHeart) => Guard(async () =>
    {
        if (running || autoPaused || session?.Simulated == true) { Log("请先暂停实骑或结束模拟训练"); return; }
        if ((isHeart ? Strap : Trainer).SelectedItem is not Peripheral device) { Log("请先扫描并选择设备"); return; }
        if (!isHeart) await Release();
        else { heart?.Dispose(); heart = null; }
        var candidate = new Radio(Log);
        Log("正在连接…");
        try { await candidate.Connect(device, isHeart); }
        catch { candidate.Dispose(); throw; }
        if (isHeart) heart = candidate;
        else bike = candidate;
        Log(isHeart ? "心率通知已订阅" : "FTMS 已连接，尚未控阻。请轻踩，确认功率与踏频后开始。");
    });

    async Task Release()
    {
        running = autoPaused = false;
        try { if (bike?.OwnsControl == true) await bike.Stop(); }
        finally { bike?.Dispose(); bike = null; }
    }

    async void Simulate(object sender, RoutedEventArgs args) => await Guard(async () =>
    {
        if (session != null) { Log("请先结束训练"); return; }
        await Release(); heart?.Dispose(); heart = null;
        Log("模拟模式，不控制设备");
    });

    int Ftp => session?.Ftp ?? (int.TryParse(LocalFtp.Text, out int value) && value is >= 50 and <= 600 ? value : Selected.Ftp);

    async Task Resume()
    {
        if (session?.Finished == true) { Log("训练已完成，请结束并保存"); return; }
        if (session != null && Real == session.Simulated) { Log("实骑断点需重新连接骑行台，或直接结束并保存"); return; }
        if (session == null && LocalFtp.Text.Trim().Length > 0 && (!int.TryParse(LocalFtp.Text, out int ftp) || ftp is < 50 or > 600)) { Log("请填写 50–600 的整数 FTP 或留空"); return; }
        if (Real && (bike!.Power == null || bike.Rpm is not >= 30)) { Log("请先轻踩至 30 rpm 以上，等待功率和踏频数据"); return; }
        if (Real && !Safe(Selected, Ftp, session?.Intensity ?? 100)) { Log("课程含超出测试范围 30–300 W 的目标，不启动 ERG"); return; }
        if (Real && !autoPaused && MessageBox.Show($"将控制骑行台，目标 {session?.Target ?? Selected.Steps[0].Watts(0,Ftp,100)} W。确认开始？", "RideLite · ERG", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        session ??= new Session { Course = Selected, Ftp = Ftp, Simulated = !Real };
        journal.Save(session);
        if (Real)
        {
            if (bike!.Power == null || bike.Rpm is not >= 30) { Log("请重新轻踩后继续"); return; }
            sent = Math.Min(60, session.Target);
            await bike.Start(sent);
        }
        recent.Clear(); stopped = 0; autoPaused = false;
        running = true;
        nextTick = Environment.TickCount64 + 1000;
        Log(Real ? "ERG 已确认 · 逐步加载" : "正在模拟，未向硬件发送指令");
    }

    static bool Safe(Course course, int ftp, int intensity) => course.Steps.All(step =>
        step.Watts(0, ftp, intensity) is >= 30 and <= 300 && step.Watts(step.Seconds - 1, ftp, intensity) is >= 30 and <= 300);

    async Task Pause(bool automatic)
    {
        var runningBeforePause = running;
        running = false; autoPaused = automatic;
        if (bike?.OwnsControl == true && runningBeforePause) await bike.Pause();
        Log(automatic ? "停踩暂停 · 复踩至 30 rpm 将恢复，点击暂停可取消自动恢复" : "已暂停");
    }

    async void Toggle(object sender, RoutedEventArgs args) => await Guard(() => running || autoPaused ? Pause(false) : Resume());
    async Task Tick()
    {
        if (session == null) return;
        if (autoPaused && bike?.Connected != true) { await Release(); Log("已断连，请手动重连并恢复"); return; }
        if (autoPaused && bike?.Rpm >= 30 && bike.Power != null) { await Resume(); return; }
        if (!running || Environment.TickCount64 < nextTick) return;
        if (Environment.TickCount64 - nextTick > 2500) { await Pause(false); Log("计时中断，请手动恢复"); return; }
        nextTick += 1000;
        Reading data;
        if (session.Simulated) data = new(session.Target, session.Course.Steps[session.Index].Rpm ?? 85, 120);
        else
        {
            if (bike?.Power is not int watts || bike.Rpm is not int rpm) throw new IOException("功率或踏频信号中断，请手动重连");
            stopped = rpm == 0 ? stopped + 1 : 0;
            if (stopped >= 5) { await Pause(true); return; }
            data = new(watts, rpm, heart?.Pulse);
        }
        recent.Enqueue(data.Watts);
        if (recent.Count > 3) recent.Dequeue();
        lastStamp = Math.Max(lastStamp + 1, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var frame = session.Tick(lastStamp, data);
        journal.Save(session, frame);
        if (session.Finished) { await Save(); return; }
        if (session.Course.Steps[session.Index].Seconds - session.Offset == 5 || session.Offset == 0) System.Media.SystemSounds.Asterisk.Play();
        if (Real && sent != session.Target && stopped == 0)
        {
            sent = Math.Min(sent + 20, session.Target);
            await bike!.Set(sent);
        }
    }

    void Update(int direction, int? delta)
    {
        if (busy || session == null || session.Finished) return;
        if (delta is int change)
        {
            var intensity = change == 0 ? 100 : Math.Clamp(session.Intensity + change, 50, 150);
            if (!session.Simulated && !Safe(session.Course, session.Ftp, intensity)) { Log("调整后超出 30–300 W，已拒绝"); return; }
            session.Intensity = intensity;
        }
        else session.Move(direction);
        _ = Guard(() => { journal.Save(session); return Task.CompletedTask; });
        Render();
    }
    void Previous(object sender, RoutedEventArgs args) => Update(-1, null);
    void Next(object sender, RoutedEventArgs args) => Update(1, null);
    void Change(object sender, RoutedEventArgs args) => Update(0, int.Parse((string)((Button)sender).Tag));
    void Folder(object sender, RoutedEventArgs args) => Process.Start(new ProcessStartInfo(root) { UseShellExecute = true });
    async void Finish(object sender, RoutedEventArgs args)
    {
        if (session != null) await Guard(Save);
    }

    async Task Save()
    {
        var ride = session!;
        string result = "没有采样，不生成 FIT";
        try { await Release(); }
        catch { MessageBox.Show("停止命令未确认，请确认骑行台已解除阻力。"); }
        var frames = journal.Frames();
        if (frames.Length > 0)
        {
            string name = (ride.Simulated ? "SIM-" : "Ride-") + DateTimeOffset.FromUnixTimeSeconds(frames[0].Time).ToLocalTime().ToString("yyyyMMdd-HHmmss") + ".fit";
            ActivityFile.Export(System.IO.Path.Combine(root, name), frames);
            result = $"已保存 {name}  ·  {Duration(frames.Length)}  ·  均功率 {ride.Work / frames.Length} W";
        }
        journal.Clear(); session = null; lastStamp = 0; recent.Clear();
        Log(result);
    }

    static string Duration(int seconds) => $"{seconds / 60:00}:{seconds % 60:00}";
    void Render()
    {
        var course = Selected;
        var index = Math.Min(session?.Index ?? 0, course.Steps.Length - 1);
        var offset = session?.Offset ?? 0;
        var step = course.Steps[index];
        int intensity = session?.Intensity ?? 100;
        var total = course.Steps.Sum(item => item.Seconds);
        var left = session?.Remaining ?? total;
        Lessons.IsEnabled = LocalFtp.IsEnabled = session == null;
        Mode.Text = (Real ? bike!.Connected ? "FTMS 已连接" : "骑行台离线" : session?.Simulated == false ? "待重连" : "模拟模式") + (heart != null ? heart.Pulse.HasValue ? "    ♥ 在线" : "    ♥ 等待数据" : "") + (running && Real ? $"   ERG 已确认 {sent} W" : "");
        Play.Content = running || autoPaused ? "暂停" : session == null ? "开始" : "继续";
        Stage.Text = $"{course.Title}    /    第 {index + 1} 段，共 {course.Steps.Length} 段    /    FTP {Ftp} W";
        Scale.Content = intensity + "%";
        Goal.Text = (session?.Target ?? step.Watts(0,Ftp,intensity)).ToString();
        Actual.Text = running && recent.Count > 0 ? recent.Average().ToString("0") : bike?.Power?.ToString() ?? "—";
        Remaining.Text = Duration(left == 0 ? 0 : step.Seconds - offset);
        Progress.Value = 100.0 * offset / step.Seconds;
        var simulated = session?.Simulated == true && running;
        Metrics.Text = $"踏频  {(simulated ? step.Rpm ?? 85 : bike?.Rpm)?.ToString() ?? "—"} / {step.Rpm?.ToString() ?? "—"} rpm       心率  {(simulated ? 120 : heart?.Pulse)?.ToString() ?? "—"} bpm       均功率  {(session?.Elapsed > 0 ? session.Work / session.Elapsed : 0)} W       距离  {session?.Distance / 1000 ?? 0:F2} km";
        Times.Text = $"已骑 {Duration(session?.Elapsed ?? 0)}     剩余 {Duration(left)}     计划 {Duration(total)}" + (index + 1 < course.Steps.Length ? $"      下一段 {course.Steps[index+1].Watts(0,Ftp,intensity)} W · {Duration(course.Steps[index+1].Seconds)}" : "      最后一段");
        var key = (course, index, Ftp, intensity, Chart.ActualWidth);
        if (key.Equals(Chart.Tag)) return;
        Chart.Tag = key;
        Chart.Children.Clear();
        double position = 0;
        var peak = Math.Max(1,course.Steps.Max(item => Math.Max(item.Watts(0,Ftp,intensity),item.Watts(item.Seconds-1,Ftp,intensity))));
        for (int segmentIndex = 0; segmentIndex < course.Steps.Length; segmentIndex++)
        {
            var item = course.Steps[segmentIndex];
            var width = Chart.ActualWidth * item.Seconds / total;
            var right = position + Math.Max(0,width - 1);
            Chart.Children.Add(new Polygon { Fill = segmentIndex == index ? Brushes.Turquoise : Brushes.SteelBlue,
                Points = new PointCollection { new(position,64), new(position,64-60.0*item.Watts(0,Ftp,intensity)/peak), new(right,64-60.0*item.Watts(item.Seconds-1,Ftp,intensity)/peak), new(right,64) } });
            position += width;
        }
    }
}
