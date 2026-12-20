namespace jomav4_api.Services;

public static class PushTestPage
{
    public const string Html = """
        <!doctype html>
        <html lang="en">
        <head>
          <meta charset="utf-8">
          <meta name="viewport" content="width=device-width, initial-scale=1">
          <title>JomaV4 Push Test</title>
          <style>
            body { font-family: system-ui, sans-serif; max-width: 720px; margin: 40px auto; padding: 0 16px; background: #f6f7fb; color: #1c1e2a; }
            .card { background: #fff; padding: 24px; border-radius: 12px; box-shadow: 0 2px 12px rgba(0,0,0,.08); }
            button { background: #3f51b5; color: #fff; border: 0; border-radius: 8px; padding: 12px 18px; font-size: 16px; cursor: pointer; }
            button:disabled { opacity: .55; cursor: default; }
            pre { background: #10131f; color: #dfe7ff; padding: 14px; border-radius: 8px; overflow-x: auto; white-space: pre-wrap; }
            .row { margin: 14px 0; }
            a { color: #3f51b5; }
          </style>
        </head>
        <body>
          <div class="card">
            <h1>JomaV4 Push Test</h1>
            <p>Send a test notification to every registered device token in Redis.</p>
            <div class="row">
              <button id="send">Send push notification</button>
              <button id="refresh" style="background:#555">Refresh devices</button>
            </div>
            <div class="row"><strong>Registered devices:</strong> <span id="count">…</span></div>
            <pre id="devices">Loading…</pre>
            <pre id="result">No notification sent yet.</pre>
            <p><a href="/api/v1/health">API health JSON</a></p>
          </div>
          <script>
            async function loadDevices() {
              const devices = document.getElementById('devices');
              try {
                const response = await fetch('/push-test/devices');
                const data = await response.json();
                document.getElementById('count').textContent = data.count;
                devices.textContent = JSON.stringify(data.devices, null, 2);
              } catch (error) {
                devices.textContent = 'Failed to load devices: ' + error;
              }
            }
            document.getElementById('refresh').addEventListener('click', loadDevices);
            document.getElementById('send').addEventListener('click', async () => {
              const button = document.getElementById('send');
              const result = document.getElementById('result');
              button.disabled = true;
              result.textContent = 'Sending…';
              try {
                const response = await fetch('/push-test/send', { method: 'POST' });
                const data = await response.json();
                result.textContent = JSON.stringify(data, null, 2);
              } catch (error) {
                result.textContent = 'Request failed: ' + error;
              } finally {
                button.disabled = false;
                await loadDevices();
              }
            });
            loadDevices();
          </script>
        </body>
        </html>
        """;
}
