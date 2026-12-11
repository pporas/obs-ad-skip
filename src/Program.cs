// 치지직 광고 스킵 - OBS 브라우저 소스(치지직 영상 후원 알림 위젯) 속 유튜브 광고 자동 건너뛰기
// .NET Framework 4.8 (Windows 10/11 기본 내장) / C# 5 - build.bat 으로 빌드
// 메모리 절약: 창은 열 때만 만들고 닫으면 완전히 해제, 트레이에서는 엔진과 아이콘만 남김
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ChzzkAdSkip
{
    // ---------------------------------------------------------------- JSON 도우미
    static class Json
    {
        static readonly JavaScriptSerializer S = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 1000 };
        public static object Parse(string s) { return S.DeserializeObject(s); }
        public static string Write(object o) { return S.Serialize(o); }
        public static object Get(object o, string key)
        {
            var d = o as Dictionary<string, object>;
            object v;
            return d != null && d.TryGetValue(key, out v) ? v : null;
        }
        public static string Str(object o, string key)
        {
            var v = Get(o, key);
            return v == null ? null : Convert.ToString(v, CultureInfo.InvariantCulture);
        }
        public static object[] Arr(object o, string key)
        {
            var v = Get(o, key);
            if (v is object[]) return (object[])v;
            if (v is ArrayList) return ((ArrayList)v).ToArray();
            return new object[0];
        }
        public static Dictionary<string, object> D(params object[] kv)
        {
            var d = new Dictionary<string, object>();
            for (int i = 0; i + 1 < kv.Length; i += 2) d[(string)kv[i]] = kv[i + 1];
            return d;
        }
    }

    // ---------------------------------------------------------------- 메모리 정리
    static class Mem
    {
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] static extern bool SetProcessWorkingSetSize(IntPtr h, IntPtr min, IntPtr max);

        // 쓰지 않는 .NET 메모리를 회수하고, 실제 메모리에서 안 쓰는 페이지를 내보냄
        public static void Trim()
        {
            try
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                SetProcessWorkingSetSize(GetCurrentProcess(), (IntPtr)(-1), (IntPtr)(-1));
            }
            catch { }
        }
    }

    // ---------------------------------------------------------------- 설정 (%APPDATA%\ChzzkAdSkip\config.json)
    class Config
    {
        public string Link = "";
        public bool Enabled = true;
        public int Port = 9222;

        static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ChzzkAdSkip");
        static readonly string FilePath = Path.Combine(Dir, "config.json");

        public static Config Load()
        {
            var c = new Config();
            try
            {
                if (File.Exists(FilePath))
                {
                    var d = Json.Parse(File.ReadAllText(FilePath, Encoding.UTF8));
                    c.Link = Json.Str(d, "link") ?? "";
                    var e = Json.Get(d, "enabled");
                    if (e is bool) c.Enabled = (bool)e;
                    var p = Json.Get(d, "port");
                    if (p != null) c.Port = Convert.ToInt32(p);
                }
            }
            catch { }
            return c;
        }

        public void Save()
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, Json.Write(Json.D("link", Link, "enabled", Enabled, "port", Port)), Encoding.UTF8);
        }
    }

    // ---------------------------------------------------------------- 광고 건너뛰기 엔진 (Chrome DevTools Protocol)
    class Engine
    {
        const string WORLD = "chzzk_adskip";
        const string BINDING = "__chzzkAdskip";
        // 유튜브 건너뛰기 버튼 (예전/현재 이름을 함께 둠. 유튜브가 이름을 바꾸면 여기에 추가)
        const string SKIP_SEL = ".ytp-skip-ad-button, .ytp-ad-skip-button, .ytp-ad-skip-button-modern, .ytp-ad-skip-button-slot button, "
            + ".ytp-ad-skip-button-container button, button[id^=\"skip-button\"]";

        // 처리하는 이벤트. 나머지(콘솔 로그, 페이지 로딩 이벤트 등)는 JSON으로 풀지 않고 버림
        static readonly string[] Wanted = { "Target.attachedToTarget", "Target.detachedFromTarget", "Page.frameNavigated", "Runtime.executionContextDestroyed", "Runtime.bindingCalled" };
        static readonly byte[] MethodPrefix = Encoding.ASCII.GetBytes("{\"method\":\"");

        // 영상 후원 위젯 속 유튜브 플레이어 프레임
        static bool IsYoutubeEmbed(string url)
        {
            return url != null && (url.StartsWith("https://www.youtube.com/embed/") || url.StartsWith("https://www.youtube-nocookie.com/embed/"));
        }

        public static bool ObsRunning()
        {
            var ps = Process.GetProcessesByName("obs64");
            foreach (var p in ps) p.Dispose();
            return ps.Length > 0;
        }

        // 유튜브 플레이어 안(격리 영역)에 심는 감시자: 화면이 바뀔 때만 확인, 필요할 때만 프로그램에 알림
        static readonly string WatcherJs = @"(() => {
  if (window.__installed) return;
  window.__installed = true;
  const SEL = " + Json.Write(SKIP_SEL) + @";
  let wasAd = false, timer = null, lastSkip = 0;
  const notify = (ev) => " + BINDING + @"(ev);
  const check = () => {
    timer = null;
    const p = document.querySelector('#movie_player, .html5-video-player');
    const ad = !!(p && (p.classList.contains('ad-showing') || p.classList.contains('ad-interrupting')));
    if (ad !== wasAd) { wasAd = ad; notify(ad ? 'ad-start' : 'ad-end'); }
    if (!ad) return;
    const b = document.querySelector(SEL);
    if (b && b.getClientRects().length > 0 && getComputedStyle(b).visibility !== 'hidden' && Date.now() - lastSkip > 1500) { lastSkip = Date.now(); notify('skip'); }
  };
  new MutationObserver(() => { if (!timer) timer = setTimeout(check, 150); })
    .observe(document.documentElement, { subtree: true, childList: true, attributes: true, attributeFilter: ['class', 'style'] });
  check();
})()";

        static readonly string FindSkipJs = "document.querySelector(" + Json.Write(SKIP_SEL) + ")";

        class Child { public string Parent; public string TargetId; }
        class Ctx { public string Session, Doc; public int ContextId, Attempts; }

        public event Action<string, int> StatusChanged;   // (상태 문구, 0 꺼짐 / 1 대기 / 2 연결됨 / 3 확인 필요)
        public event Action<string> Logged;
        public event Action<int> Skipped;

        readonly Config cfg;
        public volatile bool Enabled;
        int skipCount;
        string lastStatus;

        ClientWebSocket ws;
        readonly SemaphoreSlim sendLock = new SemaphoreSlim(1, 1);
        int msgId;
        readonly ConcurrentDictionary<int, TaskCompletionSource<object>> pending = new ConcurrentDictionary<int, TaskCompletionSource<object>>();
        readonly ConcurrentDictionary<string, Child> children = new ConcurrentDictionary<string, Child>();
        readonly ConcurrentDictionary<string, Ctx> contexts = new ConcurrentDictionary<string, Ctx>();
        readonly ConcurrentDictionary<string, byte> installed = new ConcurrentDictionary<string, byte>();
        CancellationTokenSource cts;

        public Engine(Config cfg) { this.cfg = cfg; Enabled = cfg.Enabled; }

        public void Start() { cts = new CancellationTokenSource(); Task.Run(() => MainLoop(cts.Token)); }
        public void Stop() { if (cts != null) cts.Cancel(); Reconnect(); }
        public void Reconnect() { var w = ws; if (w != null) try { w.Abort(); } catch { } }

        void Log(string s) { var h = Logged; if (h != null) h(s); }
        void SetStatus(string s, int level)
        {
            if (s == lastStatus) return;
            lastStatus = s;
            var h = StatusChanged; if (h != null) h(s, level);
        }

        static string Norm(string u) { return (u ?? "").Split('#')[0].TrimEnd('/'); }
        bool IsWidget(string url)
        {
            if (string.IsNullOrEmpty(url)) return false;
            if (string.IsNullOrEmpty(cfg.Link)) return url.Contains("chzzk.naver.com");
            return Norm(url).StartsWith(Norm(cfg.Link), StringComparison.OrdinalIgnoreCase);
        }

        static async Task Delay(int ms, CancellationToken ct) { try { await Task.Delay(ms, ct); } catch { } }

        async Task MainLoop(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                string st; int level;
                try
                {
                    if (!Enabled) { st = "자동 건너뛰기 꺼짐"; level = 0; }
                    else
                    {
                        string json = null;
                        try
                        {
                            using (var wc = new WebClient())
                            {
                                wc.Encoding = Encoding.UTF8;
                                json = await wc.DownloadStringTaskAsync("http://127.0.0.1:" + cfg.Port + "/json/list");
                            }
                        }
                        catch { }

                        if (json == null)
                        {
                            if (ObsRunning()) { st = "OBS가 일반 모드로 켜져 있음 · 종료 후 ②번으로 다시 켜기"; level = 3; }
                            else { st = "OBS 꺼짐 · ②번 버튼으로 켜기"; level = 1; }
                        }
                        else
                        {
                            // OBS 브라우저 소스 중 영상 후원 알림 URL을 쓰는 것을 찾음
                            string wsUrl = null;
                            var list = Json.Parse(json) as object[] ?? new object[0];
                            json = null;
                            foreach (var t in list)
                            {
                                var dbg = Json.Str(t, "webSocketDebuggerUrl");
                                if (Json.Str(t, "type") == "page" && dbg != null && IsWidget(Json.Str(t, "url"))) { wsUrl = dbg; break; }
                            }
                            if (wsUrl == null)
                            {
                                level = 3;
                                st = string.IsNullOrEmpty(cfg.Link)
                                    ? "OBS 연결됨 · ①번 URL을 저장해 주세요"
                                    : "OBS에 이 URL을 쓰는 브라우저 소스가 없음";
                            }
                            else
                            {
                                await RunSession(wsUrl, ct);
                                continue;
                            }
                        }
                    }
                }
                catch (Exception e) { st = "오류: " + e.Message; level = 3; }
                SetStatus(st, level);
                // OBS가 켜져 있으면 소스가 추가되는 대로 빨리 잡도록 3초, 꺼져 있으면 5초 간격
                await Delay(level == 3 ? 3000 : 5000, ct);
            }
        }

        async Task RunSession(string wsUrl, CancellationToken ct)
        {
            children.Clear(); contexts.Clear(); installed.Clear();
            var sock = new ClientWebSocket();
            sock.Options.SetBuffer(16384, 4096);
            string connectError = null;
            try { await sock.ConnectAsync(new Uri(wsUrl), ct); }
            catch (Exception e) { connectError = e.Message; }
            if (connectError != null) { sock.Dispose(); Log("위젯 연결 실패: " + connectError); await Delay(5000, ct); return; }
            ws = sock;
            SetStatus("연결됨 · 영상 후원 대기 중", 2);
            Log("OBS 영상 후원 위젯 연결됨 - 후원 대기 중");

            var recv = ReceiveLoop(sock, ct);
            try { await PrepareSession(null); }
            catch (Exception e) { Log("초기화 실패: " + e.Message); }
            await recv;

            ws = null;
            sock.Dispose();
            foreach (var p in pending.Values) p.TrySetException(new Exception("closed"));
            pending.Clear();
            children.Clear(); contexts.Clear(); installed.Clear();
            if (!ct.IsCancellationRequested) Log("위젯 연결 끊김 (OBS 종료/소스 새로고침) - 다시 찾는 중");
            await Delay(1000, ct);
        }

        async Task ReceiveLoop(ClientWebSocket sock, CancellationToken ct)
        {
            var buf = new byte[16384];
            MemoryStream big = null;   // 버퍼보다 큰 메시지가 올 때만 잠깐 사용
            try
            {
                while (sock.State == WebSocketState.Open)
                {
                    var r = await sock.ReceiveAsync(new ArraySegment<byte>(buf), ct);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                    byte[] data; int len;
                    if (big == null && r.EndOfMessage) { data = buf; len = r.Count; }
                    else
                    {
                        if (big == null) big = new MemoryStream();
                        big.Write(buf, 0, r.Count);
                        if (!r.EndOfMessage) continue;
                        data = big.GetBuffer(); len = (int)big.Length;
                    }
                    if (!Ignorable(data, len))
                    {
                        try { Handle(Encoding.UTF8.GetString(data, 0, len)); } catch { }
                    }
                    big = null;
                }
            }
            catch { }
        }

        // 필요 없는 이벤트인지 앞부분만 보고 판단 (JSON 해석과 문자열 생성을 건너뜀)
        static bool Ignorable(byte[] d, int len)
        {
            int n = MethodPrefix.Length;
            if (len <= n) return false;
            for (int i = 0; i < n; i++) if (d[i] != MethodPrefix[i]) return false;
            int end = Array.IndexOf(d, (byte)'"', n, Math.Min(len - n, 64));
            if (end < 0) return false;
            return Array.IndexOf(Wanted, Encoding.ASCII.GetString(d, n, end - n)) < 0;
        }

        void Handle(string text)
        {
            var m = Json.Parse(text);
            var idObj = Json.Get(m, "id");
            if (idObj != null)
            {
                TaskCompletionSource<object> tcs;
                if (pending.TryRemove(Convert.ToInt32(idObj), out tcs))
                {
                    var err = Json.Get(m, "error");
                    if (err != null) tcs.TrySetException(new Exception(Json.Str(err, "message")));
                    else tcs.TrySetResult(Json.Get(m, "result"));
                }
                return;
            }
            OnEvent(Json.Str(m, "method"), Json.Get(m, "params"), Json.Str(m, "sessionId"));
        }

        async Task<object> Send(string method, Dictionary<string, object> prms, string session)
        {
            var sock = ws;
            if (sock == null) throw new Exception("not connected");
            int id = Interlocked.Increment(ref msgId);
            var msg = Json.D("id", id, "method", method, "params", prms ?? new Dictionary<string, object>());
            if (session != null) msg["sessionId"] = session;
            var tcs = new TaskCompletionSource<object>();
            pending[id] = tcs;
            var bytes = Encoding.UTF8.GetBytes(Json.Write(msg));
            await sendLock.WaitAsync();
            try { await sock.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None); }
            finally { sendLock.Release(); }
            using (var timeout = new CancellationTokenSource())
            {
                var done = await Task.WhenAny(tcs.Task, Task.Delay(5000, timeout.Token));
                timeout.Cancel();
                if (done != tcs.Task) { TaskCompletionSource<object> x; pending.TryRemove(id, out x); throw new Exception("timeout " + method); }
            }
            return await tcs.Task;
        }

        async Task SendQuiet(string method, Dictionary<string, object> prms, string session)
        {
            try { await Send(method, prms, session); } catch { }
        }

        async Task PrepareSession(string s)
        {
            await Send("Page.enable", null, s);
            await Send("Runtime.enable", null, s);
            await Send("Runtime.addBinding", Json.D("name", BINDING, "executionContextName", WORLD), s);
            try { await Send("Target.setAutoAttach", Json.D("autoAttach", true, "waitForDebuggerOnStart", false, "flatten", true), s); }
            catch { }
            var r = await Send("Page.getFrameTree", null, s);
            Walk(Json.Get(r, "frameTree"), s);
        }

        void Walk(object tree, string s)
        {
            if (tree == null) return;
            var frame = Json.Get(tree, "frame");
            MaybeWatch(s, frame);
            foreach (var c in Json.Arr(tree, "childFrames")) Walk(c, s);
        }

        static string Key(string session, int ctx) { return (session ?? "") + "|" + ctx; }

        // 유튜브 프레임이면 감시자 설치. 같은 문서(frameId + loaderId)에는 한 번만
        void MaybeWatch(string s, object frame)
        {
            if (!IsYoutubeEmbed(Json.Str(frame, "url"))) return;
            var doc = (s ?? "") + "|" + Json.Str(frame, "id") + "|" + Json.Str(frame, "loaderId");
            if (!installed.TryAdd(doc, 0)) return;
            var _ = InstallWatcher(s, Json.Str(frame, "id"), doc);
        }

        async Task InstallWatcher(string s, string frameId, string doc)
        {
            try
            {
                var r = await Send("Page.createIsolatedWorld", Json.D("frameId", frameId, "worldName", WORLD), s);
                int ctx = Convert.ToInt32(Json.Get(r, "executionContextId"));
                contexts[Key(s, ctx)] = new Ctx { Session = s, ContextId = ctx, Doc = doc };
                Log("영상 후원 재생 감지 → 광고 감시 시작");
                await Send("Runtime.evaluate", Json.D("expression", WatcherJs, "contextId", ctx), s);
            }
            catch (Exception e) { byte b; installed.TryRemove(doc, out b); Log("감시 설치 실패: " + e.Message); }
        }

        void OnEvent(string method, object p, string sid)
        {
            switch (method)
            {
                case "Target.attachedToTarget":
                {
                    var child = Json.Str(p, "sessionId");
                    var info = Json.Get(p, "targetInfo");
                    var type = Json.Str(info, "type");
                    if (type == "iframe" || type == "page")
                    {
                        children[child] = new Child { Parent = sid, TargetId = Json.Str(info, "targetId") };
                        var _ = PrepareChild(child);
                    }
                    else
                    {
                        // 워커 등 iframe이 아닌 대상은 연결을 끊어 이벤트를 받지 않음
                        var _ = SendQuiet("Target.detachFromTarget", Json.D("sessionId", child), sid);
                    }
                    break;
                }
                case "Target.detachedFromTarget":
                {
                    var child = Json.Str(p, "sessionId");
                    Child x; children.TryRemove(child, out x);
                    var gone = new List<string>();
                    foreach (var kv in contexts) if (kv.Value.Session == child) gone.Add(kv.Key);
                    bool ended = false;
                    foreach (var k in gone) { Ctx y; if (contexts.TryRemove(k, out y)) ended = true; }
                    var oldDocs = new List<string>();
                    foreach (var kv in installed) if (kv.Key.StartsWith(child + "|")) oldDocs.Add(kv.Key);
                    foreach (var k in oldDocs) { byte b; installed.TryRemove(k, out b); }
                    if (ended) Log("영상 후원 끝");
                    break;
                }
                case "Page.frameNavigated":
                {
                    MaybeWatch(sid, Json.Get(p, "frame"));
                    break;
                }
                case "Runtime.executionContextDestroyed":
                {
                    Ctx y;
                    if (contexts.TryRemove(Key(sid, Convert.ToInt32(Json.Get(p, "executionContextId"))), out y))
                    {
                        byte b; installed.TryRemove(y.Doc, out b);
                        Log("영상 후원 끝");
                    }
                    break;
                }
                case "Runtime.bindingCalled":
                {
                    if (Json.Str(p, "name") != BINDING) break;
                    var key = Key(sid, Convert.ToInt32(Json.Get(p, "executionContextId")));
                    Ctx c; contexts.TryGetValue(key, out c);
                    var ev = Json.Str(p, "payload");
                    if (ev == "ad-start") { Log("광고 시작"); if (c != null) c.Attempts = 0; }
                    else if (ev == "ad-end") { Log("광고 끝"); if (c != null) c.Attempts = 0; }
                    else if (ev == "skip" && c != null && Enabled) { var _ = Skip(c); }
                    break;
                }
            }
        }

        async Task PrepareChild(string child)
        {
            try { await PrepareSession(child); } catch { }
        }

        // 자식 세션(별도 프로세스 iframe)의 화면 위치를 최상위 페이지 좌표로 환산
        async Task<PointF> OffsetOf(string session)
        {
            Child info;
            if (session == null || !children.TryGetValue(session, out info)) return new PointF(0, 0);
            var baseOff = await OffsetOf(info.Parent);
            var owner = await Send("DOM.getFrameOwner", Json.D("frameId", info.TargetId), info.Parent);
            var box = await Send("DOM.getBoxModel", Json.D("backendNodeId", Json.Get(owner, "backendNodeId")), info.Parent);
            var q = Json.Arr(Json.Get(box, "model"), "content");
            return new PointF(baseOff.X + Convert.ToSingle(q[0]), baseOff.Y + Convert.ToSingle(q[1]));
        }

        async Task Skip(Ctx c)
        {
            string objectId = null;
            try
            {
                var r = await Send("Runtime.evaluate", Json.D("expression", FindSkipJs, "contextId", c.ContextId), c.Session);
                objectId = Json.Str(Json.Get(r, "result"), "objectId");
                if (objectId == null) return;
                c.Attempts++;
                bool mouse = false;
                if (c.Attempts == 1)
                {
                    // 1차: 실제 마우스 클릭 (유튜브가 신뢰하는 입력)
                    try
                    {
                        var box = await Send("DOM.getBoxModel", Json.D("objectId", objectId), c.Session);
                        var q = Json.Arr(Json.Get(box, "model"), "content");
                        double sx = 0, sy = 0;
                        for (int i = 0; i < 8; i += 2) { sx += Convert.ToDouble(q[i]); sy += Convert.ToDouble(q[i + 1]); }
                        var off = await OffsetOf(c.Session);
                        double x = off.X + sx / 4, y = off.Y + sy / 4;
                        foreach (var type in new[] { "mouseMoved", "mousePressed", "mouseReleased" })
                            await Send("Input.dispatchMouseEvent", Json.D("type", type, "x", x, "y", y, "button", "left", "clickCount", 1), null);
                        mouse = true;
                    }
                    catch { }
                }
                if (!mouse)
                {
                    // 마우스 클릭이 안 먹혔을 때: 스크립트 클릭
                    await Send("Runtime.callFunctionOn", Json.D("objectId", objectId, "functionDeclaration", "function(){this.click()}"), c.Session);
                }
                int n = Interlocked.Increment(ref skipCount);
                Log("광고 건너뛰기 (" + (mouse ? "마우스" : "스크립트") + " 클릭)");
                var h = Skipped; if (h != null) h(n);
            }
            catch (Exception e) { Log("건너뛰기 실패: " + e.Message); }
            finally
            {
                // OBS 쪽에 버튼 참조가 남지 않게 해제
                if (objectId != null) { var _ = SendQuiet("Runtime.releaseObject", Json.D("objectId", objectId), c.Session); }
            }
        }
    }

    // ---------------------------------------------------------------- OBS 실행 / 바로가기 / 자동 실행
    static class Obs
    {
        public static string ExePath()
        {
            string dir = null;
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\OBS Studio"))
                    if (k != null) dir = k.GetValue("") as string;
            }
            catch { }
            if (string.IsNullOrEmpty(dir)) dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "obs-studio");
            var exe = Path.Combine(dir, @"bin\64bit\obs64.exe");
            return File.Exists(exe) ? exe : null;
        }

        static bool DebugReachable(int port)
        {
            try { using (var wc = new WebClient()) { wc.DownloadString("http://127.0.0.1:" + port + "/json/version"); return true; } }
            catch { return false; }
        }

        public static void Launch(IWin32Window owner, int port)
        {
            var exe = ExePath();
            if (exe == null) { MessageBox.Show(owner, "OBS 설치 위치를 찾을 수 없습니다.", "치지직 광고 스킵"); return; }
            if (Engine.ObsRunning())
            {
                MessageBox.Show(owner, DebugReachable(port)
                    ? "OBS가 이미 광고스킵 모드로 실행 중입니다."
                    : "OBS가 일반 모드로 실행 중입니다.\nOBS를 종료한 뒤 다시 눌러주세요.", "치지직 광고 스킵");
                return;
            }
            using (Process.Start(new ProcessStartInfo(exe, "--remote-debugging-port=" + port) { WorkingDirectory = Path.GetDirectoryName(exe), UseShellExecute = true })) { }
        }

        public static void CreateShortcut(IWin32Window owner, int port)
        {
            var exe = ExePath();
            if (exe == null) { MessageBox.Show(owner, "OBS 설치 위치를 찾을 수 없습니다.", "치지직 광고 스킵"); return; }
            object shell = null, lnk = null;
            try
            {
                var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "OBS (광고스킵).lnk");
                var st = Type.GetTypeFromProgID("WScript.Shell");
                shell = Activator.CreateInstance(st);
                lnk = st.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { path });
                var lt = lnk.GetType();
                lt.InvokeMember("TargetPath", BindingFlags.SetProperty, null, lnk, new object[] { exe });
                lt.InvokeMember("Arguments", BindingFlags.SetProperty, null, lnk, new object[] { "--remote-debugging-port=" + port });
                lt.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, lnk, new object[] { Path.GetDirectoryName(exe) });
                lt.InvokeMember("IconLocation", BindingFlags.SetProperty, null, lnk, new object[] { exe + ",0" });
                lt.InvokeMember("Save", BindingFlags.InvokeMethod, null, lnk, null);
                MessageBox.Show(owner, "바탕화면에 'OBS (광고스킵)' 바로가기를 만들었습니다.\n앞으로 OBS는 이 바로가기로 켜주세요.", "치지직 광고 스킵");
            }
            catch (Exception e) { MessageBox.Show(owner, "바로가기 생성 실패: " + e.Message, "치지직 광고 스킵"); }
            finally
            {
                if (lnk != null) Marshal.FinalReleaseComObject(lnk);
                if (shell != null) Marshal.FinalReleaseComObject(shell);
            }
        }
    }

    static class Startup
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string Name = "ChzzkAdSkip";
        public static bool IsOn()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue(Name) != null;
        }
        public static void Set(bool on)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue(Name, "\"" + Application.ExecutablePath + "\" --tray");
                else k.DeleteValue(Name, false);
            }
        }
    }

    // ---------------------------------------------------------------- 화면 (흰색 테마)
    static class Theme
    {
        public static readonly Color
            Bg = Hex("#F4F5F7"), Panel = Color.White, Line = Hex("#E3E6EB"),
            Text = Hex("#1A1D23"), Muted = Hex("#6B7280"), LogText = Hex("#4B5563"),
            Accent = Hex("#00D564"), AccentHover = Hex("#00C45C"), AccentDown = Hex("#00AE51"), OnAccent = Hex("#06210F"),
            WarnBg = Hex("#FFF4D6"), WarnText = Hex("#7A5300"), ToggleOff = Hex("#D5D9E0"),
            Green = Hex("#2FD27A"), Yellow = Hex("#F5C542"), Red = Hex("#FF5A5A"), Grey = Hex("#B0B5BD");

        public static float S = 1f; // DPI 배율

        static Color Hex(string h) { return ColorTranslator.FromHtml(h); }

        // 설치된 글꼴 전체를 훑지 않고 Pretendard만 확인
        static readonly string FontName = PickFont();
        static string PickFont()
        {
            try { using (new FontFamily("Pretendard")) return "Pretendard"; }
            catch { return "맑은 고딕"; }
        }

        // 같은 글꼴은 한 번만 만들어 재사용 (창을 다시 열어도 새로 만들지 않음)
        static readonly Dictionary<string, Font> fonts = new Dictionary<string, Font>();
        public static Font F(float pt, FontStyle st = FontStyle.Regular)
        {
            var key = pt.ToString(CultureInfo.InvariantCulture) + "|" + (int)st;
            Font f;
            if (!fonts.TryGetValue(key, out f)) fonts[key] = f = new Font(FontName, pt, st);
            return f;
        }

        // 0 꺼짐(회색) / 1 대기(노랑) / 2 연결됨(초록) / 3 확인 필요(빨강)
        public static Color Level(int l) { return l == 2 ? Green : l == 1 ? Yellow : l == 3 ? Red : Grey; }

        public static GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            float d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        static readonly MethodInfo SetStyleMethod = typeof(Control).GetMethod("SetStyle", BindingFlags.NonPublic | BindingFlags.Instance);
        static readonly object[] SmoothArgs = { ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                    | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true };
        public static void Smooth(Control c)
        {
            SetStyleMethod.Invoke(c, SmoothArgs);
            c.BackColor = Color.Transparent;
        }

        public static Icon MakeIcon(Color c)
        {
            using (var bmp = new Bitmap(32, 32))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var b = new SolidBrush(c)) g.FillEllipse(b, 1, 1, 30, 30);
                    g.FillPolygon(Brushes.White, new[] { new Point(10, 9), new Point(10, 23), new Point(20, 16) });
                    g.FillRectangle(Brushes.White, 21, 9, 3, 14);
                }
                return Icon.FromHandle(bmp.GetHicon());
            }
        }
    }

    // 둥근 카드 / 입력칸 테두리
    class Card : Panel
    {
        public Color Fill = Theme.Panel, Border = Theme.Line;
        public float Radius = 10, BorderWidth = 1;
        public Card() { Theme.Smooth(this); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float bw = BorderWidth * Theme.S, half = bw / 2;
            using (var p = Theme.Round(new RectangleF(half, half, Width - bw - 1, Height - bw - 1), Radius * Theme.S))
            using (var b = new SolidBrush(Fill))
            using (var pen = new Pen(Border, bw))
            {
                g.FillPath(b, p);
                g.DrawPath(pen, p);
            }
        }
    }

    // 둥근 버튼 (초록 기본 / 흰색 보조)
    class RButton : Control
    {
        public bool Primary = true;
        bool hover, down;
        public RButton() { Theme.Smooth(this); Cursor = Cursors.Hand; Font = Theme.F(9.75f, FontStyle.Bold); }
        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { down = true; Invalidate(); } base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color fill, border, text;
            if (Primary) { fill = down ? Theme.AccentDown : hover ? Theme.AccentHover : Theme.Accent; border = fill; text = Theme.OnAccent; }
            else { fill = down ? Theme.Line : hover ? Theme.Bg : Theme.Panel; border = Theme.Line; text = Theme.Text; }
            using (var p = Theme.Round(new RectangleF(0.5f, 0.5f, Width - 2, Height - 2), 6 * Theme.S))
            using (var b = new SolidBrush(fill))
            using (var pen = new Pen(border))
            {
                g.FillPath(b, p);
                g.DrawPath(pen, p);
            }
            TextRenderer.DrawText(g, Text, Font, ClientRectangle, text,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }
    }

    // 상태 점 (초록일 때 은은하게 빛남)
    class Lamp : Control
    {
        int level = 1;
        public int Level { get { return level; } set { level = value; Invalidate(); } }
        public Lamp() { Theme.Smooth(this); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var c = Theme.Level(level);
            float cx = Width / 2f, cy = Height / 2f, r = 6 * Theme.S;
            if (level == 2)
                using (var glow = new SolidBrush(Color.FromArgb(28, c)))
                    for (int i = 3; i >= 1; i--)
                    {
                        float gr = r + i * 1.6f * Theme.S;
                        g.FillEllipse(glow, cx - gr, cy - gr, gr * 2, gr * 2);
                    }
            using (var b = new SolidBrush(c)) g.FillEllipse(b, cx - r, cy - r, r * 2, r * 2);
        }
    }

    // 초록 번호 원 + 굵은 제목
    class SectionTitle : Control
    {
        public string Num;
        public SectionTitle() { Theme.Smooth(this); Font = Theme.F(10.5f, FontStyle.Bold); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int x = 0;
            if (Num != null)
            {
                int d = (int)(20 * Theme.S), top = (Height - d) / 2;
                using (var b = new SolidBrush(Theme.Accent)) g.FillEllipse(b, 0, top, d, d);
                TextRenderer.DrawText(g, Num, Theme.F(8.25f, FontStyle.Bold), new Rectangle(0, top, d, d), Theme.OnAccent,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
                x = d + (int)(8 * Theme.S);
            }
            TextRenderer.DrawText(g, Text, Font, new Rectangle(x, 0, Width - x, Height), Theme.Text,
                TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        }
    }

    // 켜기/끄기 스위치
    class Toggle : Control
    {
        bool on;
        public event EventHandler CheckedChanged;
        public bool Checked
        {
            get { return on; }
            set { if (on == value) return; on = value; Invalidate(); var h = CheckedChanged; if (h != null) h(this, EventArgs.Empty); }
        }
        public Toggle() { Theme.Smooth(this); Cursor = Cursors.Hand; }
        protected override void OnClick(EventArgs e) { Checked = !Checked; base.OnClick(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float h = 20 * Theme.S, w = 36 * Theme.S, top = (Height - h) / 2, k = h - 4 * Theme.S;
            using (var p = Theme.Round(new RectangleF(0, top, w, h), h / 2))
            using (var b = new SolidBrush(on ? Theme.Accent : Theme.ToggleOff)) g.FillPath(b, p);
            float kx = on ? w - k - 2 * Theme.S : 2 * Theme.S;
            g.FillEllipse(Brushes.White, kx, top + 2 * Theme.S, k, k);
            int tx = (int)(w + 8 * Theme.S);
            TextRenderer.DrawText(g, Text, Font, new Rectangle(tx, 0, Width - tx, Height), Theme.Text,
                TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        }
    }

    // 노란 안내 박스
    class Note : Control
    {
        public Note() { Theme.Smooth(this); Font = Theme.F(9f); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var p = Theme.Round(new RectangleF(0, 0, Width - 1, Height - 1), 6 * Theme.S))
            using (var b = new SolidBrush(Theme.WarnBg)) g.FillPath(b, p);
            var r = Rectangle.Inflate(ClientRectangle, -(int)(10 * Theme.S), -(int)(7 * Theme.S));
            TextRenderer.DrawText(g, Text, Font, r, Theme.WarnText, TextFormatFlags.WordBreak | TextFormatFlags.Left | TextFormatFlags.Top);
        }
    }

    // ---------------------------------------------------------------- 프로그램 본체: 엔진 + 트레이 (창은 필요할 때만)
    class App : ApplicationContext
    {
        public const int MaxLogs = 100;

        public readonly Config Cfg;
        public readonly Engine Engine;
        public readonly Icon AppIcon;
        public readonly Queue<string> Logs = new Queue<string>();
        public string StatusText = "시작 중...";
        public int StatusLevel = 1, SkipCount;

        readonly SynchronizationContext ui;
        readonly NotifyIcon tray;
        readonly ToolStripMenuItem miEnabled;
        readonly Icon[] icons = new Icon[4];
        readonly System.Threading.Timer trimTimer;
        volatile MainForm form;
        bool balloonShown, exiting;

        public App(bool showWindow)
        {
            ui = new WindowsFormsSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(ui);

            Cfg = Config.Load();
            Engine = new Engine(Cfg);
            for (int i = 0; i < 4; i++) icons[i] = Theme.MakeIcon(Theme.Level(i));
            AppIcon = Theme.MakeIcon(Theme.Accent);

            var menu = new ContextMenuStrip { Font = Theme.F(9.75f) };
            menu.Items.Add("열기", null, (s, e) => ShowWindow());
            miEnabled = new ToolStripMenuItem("광고 자동 건너뛰기", null, (s, e) => SetEnabled(!Cfg.Enabled)) { Checked = Cfg.Enabled };
            menu.Items.Add(miEnabled);
            menu.Items.Add("OBS 실행 (광고스킵 모드)", null, (s, e) => Obs.Launch(form, Cfg.Port));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("종료", null, (s, e) => Exit());
            tray = new NotifyIcon { Icon = icons[1], Text = "치지직 광고 스킵", Visible = true, ContextMenuStrip = menu };
            tray.DoubleClick += (s, e) => ShowWindow();

            Engine.StatusChanged += (text, level) => Post(() =>
            {
                StatusText = text; StatusLevel = level;
                tray.Icon = icons[level];
                var tip = "치지직 광고 스킵 - " + text;
                tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
                var f = form; if (f != null) f.ShowStatus(text, level);
            });
            Engine.Logged += line => Post(() => Log(line));
            Engine.Skipped += n => Post(() =>
            {
                SkipCount = n;
                var f = form; if (f != null) f.ShowCount(n);
            });

            // 창이 닫혀 있을 때 5분마다 메모리 정리
            trimTimer = new System.Threading.Timer(_ => { if (form == null) Mem.Trim(); });
            Engine.Start();
            if (showWindow) ShowWindow();
            else trimTimer.Change(3000, 300000);
        }

        public void Post(Action a)
        {
            try { ui.Post(_ => a(), null); } catch { }
        }

        public void Log(string line)
        {
            var s = DateTime.Now.ToString("HH:mm:ss") + "   " + line;
            Logs.Enqueue(s);
            while (Logs.Count > MaxLogs) Logs.Dequeue();
            var f = form; if (f != null) f.AddLog(s);
        }

        public void ShowWindow()
        {
            if (exiting) return;
            var f = form;
            if (f == null)
            {
                trimTimer.Change(Timeout.Infinite, Timeout.Infinite);
                f = form = new MainForm(this);
                f.FormClosed += (s, e) =>
                {
                    form = null;
                    if (exiting) return;
                    if (!balloonShown)
                    {
                        balloonShown = true;
                        tray.ShowBalloonTip(3000, "치지직 광고 스킵", "트레이에서 계속 동작합니다. 종료는 트레이 아이콘 우클릭 → 종료", ToolTipIcon.Info);
                    }
                    trimTimer.Change(1000, 300000);   // 창이 해제된 뒤 메모리 정리
                };
                f.Show();
            }
            else
            {
                if (f.WindowState == FormWindowState.Minimized) f.WindowState = FormWindowState.Normal;
            }
            f.Activate();
        }

        public void SetEnabled(bool on)
        {
            if (Cfg.Enabled == on) return;
            Cfg.Enabled = on;
            try { Cfg.Save(); } catch { }
            Engine.Enabled = on;
            miEnabled.Checked = on;
            var f = form; if (f != null) f.SetToggle(on);
            Engine.Reconnect();
        }

        public void SaveLink(string link)
        {
            Cfg.Link = link;
            Cfg.Save();
            Engine.Reconnect();
            Log("URL 저장됨");
        }

        public void Exit()
        {
            exiting = true;
            Engine.Stop();
            var f = form; if (f != null) f.Close();
            trimTimer.Dispose();
            tray.Visible = false;
            tray.Dispose();
            ExitThread();
        }
    }

    class MainForm : Form
    {
        readonly App app;
        readonly TextBox txtLink;
        readonly Card inputBox;
        readonly Toggle tglEnabled;
        readonly Lamp headerLamp, statusLamp;
        readonly Label lblStatus, lblCount;
        readonly ListBox lstLog;

        static Label Muted(string text, int x, int y, int w, int h)
        {
            return new Label { Text = text, Location = new Point(x, y), Size = new Size(w, h), ForeColor = Theme.Muted, BackColor = Theme.Panel, Font = Theme.F(9f) };
        }

        public MainForm(App app)
        {
            this.app = app;
            var cfg = app.Cfg;

            SuspendLayout();
            AutoScaleDimensions = new SizeF(96f, 96f);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "치지직 광고 스킵";
            Font = Theme.F(9.75f);
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            DoubleBuffered = true;
            ClientSize = new Size(460, 648);
            Icon = app.AppIcon;

            const int P = 16, W = 428, IN = 14, IW = 400;

            // 머리글
            Controls.Add(new Label { Text = "치지직 광고 스킵", Font = Theme.F(13.5f, FontStyle.Bold), Location = new Point(P, 14), AutoSize = true, BackColor = Theme.Bg });
            headerLamp = new Lamp { Location = new Point(P + W - 22, 16), Size = new Size(24, 24), Level = app.StatusLevel };
            Controls.Add(headerLamp);

            // ① 알림 URL
            int y = 56;
            var c1 = new Card { Location = new Point(P, y), Size = new Size(W, 166) };
            c1.Controls.Add(new SectionTitle { Num = "1", Text = "치지직 영상 후원 알림 URL", Location = new Point(IN, 12), Size = new Size(IW, 24) });
            inputBox = new Card { Fill = Theme.Bg, Radius = 6, Location = new Point(IN, 44), Size = new Size(270, 34) };
            txtLink = new TextBox
            {
                BorderStyle = BorderStyle.None, BackColor = Theme.Bg, ForeColor = Theme.Text, Font = Theme.F(9.75f),
                Location = new Point(10, 8), Width = 250, UseSystemPasswordChar = true, Text = cfg.Link
            };
            txtLink.Enter += (s, e) => { inputBox.Border = Theme.Accent; inputBox.BorderWidth = 2; inputBox.Invalidate(); };
            txtLink.Leave += (s, e) => { inputBox.Border = Theme.Line; inputBox.BorderWidth = 1; inputBox.Invalidate(); };
            txtLink.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; SaveLink(); } };
            inputBox.Controls.Add(txtLink);
            inputBox.Click += (s, e) => txtLink.Focus();
            c1.Controls.Add(inputBox);
            var btnShow = new RButton { Primary = false, Text = "보기", Location = new Point(IN + 276, 44), Size = new Size(56, 34) };
            btnShow.Click += (s, e) =>
            {
                txtLink.UseSystemPasswordChar = !txtLink.UseSystemPasswordChar;
                btnShow.Text = txtLink.UseSystemPasswordChar ? "보기" : "숨김";
            };
            c1.Controls.Add(btnShow);
            var btnSave = new RButton { Text = "저장", Location = new Point(IN + 338, 44), Size = new Size(62, 34) };
            btnSave.Click += (s, e) => SaveLink();
            c1.Controls.Add(btnSave);
            c1.Controls.Add(Muted("치지직 스튜디오의 '영상 후원 알림' URL을 붙여 넣으세요.\nOBS 브라우저 소스에 넣은 URL과 같아야 합니다.", IN, 86, IW, 36));
            c1.Controls.Add(new Note { Text = "이 URL은 방송 화면이나 다른 사람에게 보여주지 마세요.", Location = new Point(IN, 124), Size = new Size(IW, 30) });
            Controls.Add(c1);

            // ② OBS 실행
            y += 166 + 12;
            var c2 = new Card { Location = new Point(P, y), Size = new Size(W, 136) };
            c2.Controls.Add(new SectionTitle { Num = "2", Text = "OBS를 광고스킵 모드로 켜기", Location = new Point(IN, 12), Size = new Size(IW, 24) });
            c2.Controls.Add(Muted("이 버튼이나 바로가기로 켠 OBS에서만 광고를 건너뛸 수 있어요.\nOBS가 이미 켜져 있다면 먼저 종료하세요.", IN, 42, IW, 36));
            var btnObs = new RButton { Text = "OBS 실행", Location = new Point(IN, 86), Size = new Size(194, 36) };
            btnObs.Click += (s, e) => Obs.Launch(this, cfg.Port);
            c2.Controls.Add(btnObs);
            var btnLnk = new RButton { Primary = false, Text = "바탕화면 바로가기 만들기", Location = new Point(IN + 206, 86), Size = new Size(194, 36) };
            btnLnk.Click += (s, e) => Obs.CreateShortcut(this, cfg.Port);
            c2.Controls.Add(btnLnk);
            Controls.Add(c2);

            // 상태 + 기록
            y += 136 + 12;
            var c3 = new Card { Location = new Point(P, y), Size = new Size(W, 206) };
            statusLamp = new Lamp { Location = new Point(IN - 4, 10), Size = new Size(24, 24), Level = app.StatusLevel };
            c3.Controls.Add(statusLamp);
            lblStatus = new Label { Text = app.StatusText, Location = new Point(IN + 22, 13), Size = new Size(254, 40), Font = Theme.F(9.75f, FontStyle.Bold), BackColor = Theme.Panel };
            c3.Controls.Add(lblStatus);
            lblCount = new Label { Text = "건너뛴 광고 " + app.SkipCount + "개", Location = new Point(IN + 280, 13), Size = new Size(120, 20), TextAlign = ContentAlignment.TopRight, ForeColor = Theme.Muted, BackColor = Theme.Panel, Font = Theme.F(9f) };
            c3.Controls.Add(lblCount);
            tglEnabled = new Toggle { Text = "광고 자동 건너뛰기", Location = new Point(IN, 56), Size = new Size(190, 26), Checked = cfg.Enabled };
            tglEnabled.CheckedChanged += (s, e) => app.SetEnabled(tglEnabled.Checked);
            c3.Controls.Add(tglEnabled);
            var tglStartup = new Toggle { Text = "Windows 시작 시 실행", Location = new Point(IN + 206, 56), Size = new Size(194, 26), Checked = Startup.IsOn() };
            tglStartup.CheckedChanged += (s, e) => { try { Startup.Set(tglStartup.Checked); } catch { } };
            c3.Controls.Add(tglStartup);
            c3.Controls.Add(new Panel { Location = new Point(IN, 92), Size = new Size(IW, 1), BackColor = Theme.Line });
            lstLog = new ListBox
            {
                Location = new Point(IN, 100), Size = new Size(IW, 94), BorderStyle = BorderStyle.None, IntegralHeight = false,
                BackColor = Theme.Panel, ForeColor = Theme.LogText, Font = Theme.F(9f)
            };
            lstLog.BeginUpdate();
            foreach (var line in app.Logs) lstLog.Items.Add(line);
            lstLog.EndUpdate();
            if (lstLog.Items.Count > 0) lstLog.TopIndex = lstLog.Items.Count - 1;
            c3.Controls.Add(lstLog);
            Controls.Add(c3);

            // 바닥 안내
            y += 206 + 12;
            Controls.Add(new Label
            {
                Text = "창을 닫으면 작업 표시줄 오른쪽 트레이(^)에서 계속 실행됩니다.\n다시 열기: 트레이 아이콘 더블클릭",
                Location = new Point(P, y), Size = new Size(W, 36), TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = Theme.Muted, BackColor = Theme.Bg, Font = Theme.F(9f)
            });

            ResumeLayout(false);
        }

        public void ShowStatus(string text, int level)
        {
            lblStatus.Text = text;
            statusLamp.Level = level;
            headerLamp.Level = level;
        }

        public void ShowCount(int n) { lblCount.Text = "건너뛴 광고 " + n + "개"; }

        public void SetToggle(bool on) { tglEnabled.Checked = on; }

        public void AddLog(string line)
        {
            lstLog.Items.Add(line);
            while (lstLog.Items.Count > App.MaxLogs) lstLog.Items.RemoveAt(0);
            lstLog.TopIndex = lstLog.Items.Count - 1;
        }

        void SaveLink()
        {
            var link = txtLink.Text.Trim();
            if (link.Length > 0 && !link.Contains("chzzk.naver.com"))
                MessageBox.Show(this, "치지직 링크가 아닌 것 같습니다. 그래도 저장합니다.", "치지직 광고 스킵");
            app.SaveLink(link);
        }
    }

    static class Program
    {
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main(string[] args)
        {
            bool created;
            var mutex = new Mutex(true, "ChzzkAdSkip_Single", out created);
            var showEvt = new EventWaitHandle(false, EventResetMode.AutoReset, "ChzzkAdSkip_Show");
            if (!created) { showEvt.Set(); return; } // 이미 실행 중이면 기존 창을 띄움

            GCSettings.LatencyMode = GCLatencyMode.Batch;   // 백그라운드 GC를 쓰지 않음 (작은 프로그램이라 충분)
            try { SetProcessDPIAware(); } catch { }
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) Theme.S = g.DpiX / 96f;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            var app = new App(Array.IndexOf(args, "--tray") < 0);
            // 두 번째 실행 신호를 전용 스레드 없이 스레드 풀에서 기다림
            ThreadPool.RegisterWaitForSingleObject(showEvt, (s, t) => app.Post(app.ShowWindow), null, Timeout.Infinite, false);
            Application.Run(app);
            GC.KeepAlive(mutex);
        }
    }
}
