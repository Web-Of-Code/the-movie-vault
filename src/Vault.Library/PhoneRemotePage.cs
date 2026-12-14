namespace Vault.Library;

/// <summary>
/// The controller page a phone opens from the QR code: a D-pad around an OK (A) button, Back, Menu, page/seek jumps,
/// audio and subtitles. Self-contained (no fonts or scripts from the internet). Held buttons re-send every 250 ms as a
/// heartbeat, so a button stays held on the TV until it is let go, and is released if the phone goes quiet.
/// </summary>
public static class PhoneRemotePage
{
    public const string Html = """
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1, maximum-scale=1, user-scalable=no, viewport-fit=cover">
<meta name="theme-color" content="#090b12">
<title>Movie Vault remote</title>
<style>
  :root { --bg:#090b12; --panel:#141826; --text:#e8ecf6; --muted:#8a93ad; --a:#2f80ff; --b:#a23cff; }
  * { box-sizing:border-box; -webkit-tap-highlight-color:transparent; user-select:none; -webkit-user-select:none; }
  html, body { margin:0; height:100%; background:var(--bg); color:var(--text);
    font-family:system-ui, -apple-system, "Segoe UI", Roboto, sans-serif; overscroll-behavior:none; touch-action:none; }
  main { min-height:100%; display:flex; flex-direction:column; align-items:center; gap:22px;
    padding:max(18px, env(safe-area-inset-top)) 18px max(18px, env(safe-area-inset-bottom)); }
  header { width:100%; max-width:420px; display:flex; align-items:center; justify-content:space-between; }
  h1 { margin:0; font-size:15px; letter-spacing:.28em; font-weight:600; }
  #status { font-size:13px; color:var(--muted); display:flex; align-items:center; gap:8px; }
  #status i { width:9px; height:9px; border-radius:50%; background:#3ecf6e; display:inline-block; }
  #status.off i { background:#ff5a5a; }
  .pad { position:relative; width:min(84vw, 340px); aspect-ratio:1; border-radius:50%;
    background:radial-gradient(circle at 50% 40%, #1d2336, var(--panel)); box-shadow:0 0 0 2px #232a40 inset; }
  .pad button { position:absolute; border:0; background:transparent; color:var(--text); font-size:30px; }
  .pad .up    { left:33%; top:2%;  width:34%; height:31%; }
  .pad .down  { left:33%; bottom:2%; width:34%; height:31%; }
  .pad .left  { left:2%;  top:33%; width:31%; height:34%; }
  .pad .right { right:2%; top:33%; width:31%; height:34%; }
  .pad .ok { left:31%; top:31%; width:38%; height:38%; border-radius:50%; font-size:22px; font-weight:700; letter-spacing:.08em;
    background:linear-gradient(135deg, var(--a), var(--b)); box-shadow:0 6px 24px rgba(120,80,255,.35); }
  .row { width:100%; max-width:420px; display:grid; grid-template-columns:repeat(3, 1fr); gap:12px; }
  .row.two { grid-template-columns:repeat(2, 1fr); }
  .key { height:62px; border:0; border-radius:18px; background:var(--panel); color:var(--text); font-size:16px; font-weight:600;
    box-shadow:0 0 0 2px #232a40 inset; display:flex; flex-direction:column; align-items:center; justify-content:center; gap:2px; }
  .key small { color:var(--muted); font-size:12px; font-weight:500; }
  button.down-now { filter:brightness(1.5); transform:scale(.96); }
  .pad button.down-now { transform:none; color:#fff; text-shadow:0 0 12px var(--b); }
  p.hint { margin:0; max-width:420px; text-align:center; color:var(--muted); font-size:13px; line-height:1.45; }
</style>
</head>
<body>
<main>
  <header><h1>THE MOVIE VAULT</h1><span id="status"><i></i><span>Connected</span></span></header>
  <div class="pad">
    <button class="up" data-c="Up" aria-label="Up">&#9650;</button>
    <button class="left" data-c="Left" aria-label="Left">&#9664;</button>
    <button class="ok" data-c="Select" aria-label="OK">OK</button>
    <button class="right" data-c="Right" aria-label="Right">&#9654;</button>
    <button class="down" data-c="Down" aria-label="Down">&#9660;</button>
  </div>
  <div class="row">
    <button class="key" data-c="Back">Back<small>B</small></button>
    <button class="key" data-c="Menu">Menu<small>&#8801;</small></button>
    <button class="key" data-c="View">Full screen<small>View</small></button>
  </div>
  <div class="row two">
    <button class="key" data-c="PageLeft">&#171; Jump<small>&minus;5 min &middot; page</small></button>
    <button class="key" data-c="PageRight">Jump &#187;<small>+5 min &middot; page</small></button>
  </div>
  <div class="row two">
    <button class="key" data-c="X">Audio<small>X &middot; delete letter</small></button>
    <button class="key" data-c="Y">Subtitles<small>Y &middot; search</small></button>
  </div>
  <p class="hint">Hold an arrow to keep moving. In the player: OK plays and pauses, &#9664; &#9654; skip back 10 s and forward 30 s.</p>
</main>
<script>
(() => {
  const key = new URLSearchParams(location.search).get('k') || '';
  const status = document.getElementById('status');
  const label = status.querySelector('span');
  const timers = new Map();
  function online(ok) {
    status.classList.toggle('off', !ok);
    label.textContent = ok ? 'Connected' : 'Not connected';
  }
  function send(c, s) {
    fetch('/p?k=' + encodeURIComponent(key) + '&c=' + c + '&s=' + s, { cache: 'no-store' })
      .then(r => online(r.ok || r.status === 204)).catch(() => online(false));
  }
  function press(button, c) {
    if (timers.has(c)) return;
    button.classList.add('down-now');
    if (navigator.vibrate) navigator.vibrate(12);
    send(c, 1);
    timers.set(c, setInterval(() => send(c, 1), 250)); // Heartbeat: still held.
  }
  function release(button, c) {
    if (!timers.has(c)) return;
    clearInterval(timers.get(c));
    timers.delete(c);
    button.classList.remove('down-now');
    send(c, 0);
  }
  document.querySelectorAll('button[data-c]').forEach(button => {
    const c = button.dataset.c;
    button.addEventListener('pointerdown', e => { e.preventDefault(); button.setPointerCapture(e.pointerId); press(button, c); });
    for (const type of ['pointerup', 'pointercancel', 'lostpointercapture'])
      button.addEventListener(type, () => release(button, c));
  });
  document.addEventListener('contextmenu', e => e.preventDefault());
  // Locking the phone or switching apps lets go of everything.
  document.addEventListener('visibilitychange', () => {
    if (document.hidden)
      document.querySelectorAll('button[data-c]').forEach(b => release(b, b.dataset.c));
  });
})();
</script>
</body>
</html>
""";
}
