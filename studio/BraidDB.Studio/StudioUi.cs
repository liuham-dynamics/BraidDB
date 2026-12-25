namespace BraidDB.Studio;

internal static class StudioUi
{
    public const string Page = """
<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>BraidDB Studio</title>
  <style>
    body { font-family: system-ui, sans-serif; margin: 16px; color: #1d2330; background: #f6f7fa; }
    h1 { margin: 0 0 12px; font-size: 22px; }
    .card { background: white; border: 1px solid #d9deea; border-radius: 8px; padding: 12px; margin-bottom: 12px; }
    label { font-size: 12px; color: #4c566a; display: block; margin-bottom: 2px; }
    input, textarea, button { font: inherit; padding: 6px 8px; }
    input[type=text], textarea { width: 100%; box-sizing: border-box; border: 1px solid #c7cede; border-radius: 4px; }
    textarea { font-family: ui-monospace, monospace; min-height: 70px; }
    button { cursor: pointer; border: 1px solid #4a6cf7; background: #4a6cf7; color: white; border-radius: 4px; }
    button.secondary { background: #eef1f8; color: #1d2330; border-color: #c7cede; }
    .row { display: flex; gap: 8px; align-items: end; flex-wrap: wrap; }
    .row > div { flex: 1 1 180px; }
    pre { background: #101622; color: #e6edf7; padding: 10px; border-radius: 6px; overflow: auto; max-height: 320px; }
    .status { color: #4c566a; font-size: 13px; }
    .grid { display: grid; grid-template-columns: 1fr 1fr; gap: 12px; }
    @media (max-width: 900px) { .grid { grid-template-columns: 1fr; } }
  </style>
</head>
<body>
  <h1>BraidDB Studio <span class="status" id="status">(no database open)</span></h1>

  <div class="card">
    <div class="row">
      <div><label for="dbPath">Database path (.braid)</label><input id="dbPath" type="text" placeholder="C:\path\app.braid" /></div>
      <div><label for="dbPassphrase">Encryption passphrase (optional)</label><input id="dbPassphrase" type="password" autocomplete="off" /></div>
      <div style="flex:0 0 auto"><label><input id="readWrite" type="checkbox" /> Read-write</label></div>
      <div style="flex:0 0 auto"><button onclick="openDb()">Open</button></div>
      <div style="flex:0 0 auto"><button class="secondary" onclick="api('POST','/api/close')">Close</button></div>
    </div>
  </div>

  <div class="grid">
    <div class="card">
      <h3>Info / graph</h3>
      <button class="secondary" onclick="info()">Refresh info</button>
      <button class="secondary" onclick="graph()">Load graph preview</button>
      <pre id="infoOut">-</pre>
    </div>
    <div class="card">
      <h3>Text query (Cypher-compatible, GQL-aligned subset)</h3>
      <textarea id="queryText" placeholder="MATCH (n) RETURN n LIMIT 25"></textarea>
      <div style="margin-top:8px"><button onclick="runQuery()">Run query</button> <span id="queryStatus" class="status"></span></div>
      <pre id="queryOut">-</pre>
    </div>
  </div>

  <div class="grid">
    <div class="card">
      <h3>Create node</h3>
      <div class="row">
        <div><label>Label</label><input id="nodeLabel" type="text" placeholder="Person" /></div>
        <div><label>Properties JSON</label><input id="nodeProps" type="text" value='{"name":"Alice","age":30}' /></div>
        <div style="flex:0 0 auto"><button onclick="createNode()">Create</button></div>
      </div>
      <pre id="nodeOut">-</pre>
    </div>
    <div class="card">
      <h3>Operational</h3>
      <div class="row">
        <div><label>Backup destination</label><input id="backupPath" type="text" placeholder="C:\path\backup.braid" /></div>
        <div style="flex:0 0 auto"><button class="secondary" onclick="backup()">Backup</button></div>
        <div style="flex:0 0 auto"><button class="secondary" onclick="checkpoint()">Checkpoint</button></div>
      </div>
      <div class="row" style="margin-top:10px">
        <div><label>Legacy source (.sliccdb/.siccdb)</label><input id="importSource" type="text" /></div>
        <div><label>Destination .braid</label><input id="importDest" type="text" /></div>
    <div><label>Destination encryption passphrase (optional)</label><input id="importPassphrase" type="password" autocomplete="off" /></div>
      </div>
      <div style="margin-top:8px">
        <label><input id="importOverwrite" type="checkbox" /> Overwrite existing destination (backup first)</label>
        <button class="secondary" onclick="dryRunImport()">Dry-run import</button>
        <button class="secondary" onclick="importLegacy()">Import</button>
      </div>
      <pre id="opsOut">-</pre>
    </div>
  </div>

  <script>
    let base = '';
    function show(id, value) { document.getElementById(id).textContent = typeof value === 'string' ? value : JSON.stringify(value, null, 2); }
    function params(extra) { return Object.assign({ method: 'POST', headers: { 'Content-Type': 'application/json' } }, extra || {}); }
    async function api(method, url, body, outId) {
      try {
        const res = await fetch(url, { method, headers: { 'Content-Type': 'application/json' }, body: body === undefined ? undefined : JSON.stringify(body) });
        const text = await res.text();
        let data; try { data = JSON.parse(text); } catch { data = text; }
        if (outId) show(outId, data);
        if (!res.ok) { if (!outId) alert((data && data.message) || text); return null; }
        return data;
      } catch (e) { if (outId) show(outId, String(e)); else alert(String(e)); return null; }
    }
    async function openDb() {
      const passphrase = document.getElementById('dbPassphrase').value;
      const data = await api('POST', '/api/open', { path: document.getElementById('dbPath').value, write: document.getElementById('readWrite').checked, passphrase: passphrase || null });
      if (data) { document.getElementById('status').textContent = '(' + data.path + ')'; info(); }
    }
    async function info() { const data = await api('GET', '/api/info'); if (data) show('infoOut', data); }
    async function graph() { const data = await api('GET', '/api/graph?limit=100'); if (data) show('infoOut', data); }
    async function runQuery() {
      document.getElementById('queryStatus').textContent = 'running...';
      const data = await api('POST', '/api/query', { text: document.getElementById('queryText').value }, 'queryOut');
      document.getElementById('queryStatus').textContent = data ? 'ok' : 'error';
    }
    async function createNode() {
      let props = {};
      try { props = JSON.parse(document.getElementById('nodeProps').value || '{}'); } catch (e) { show('nodeOut', 'Invalid JSON properties'); return; }
      await api('POST', '/api/nodes', { label: document.getElementById('nodeLabel').value, properties: props }, 'nodeOut');
    }
    async function checkpoint() { await api('POST', '/api/checkpoint', {}, 'opsOut'); }
    async function backup() { await api('POST', '/api/backup', { destination: document.getElementById('backupPath').value }, 'opsOut'); }
    async function dryRunImport() { await api('POST', '/api/import/dryrun', { source: document.getElementById('importSource').value }, 'opsOut'); }
    async function importLegacy() {
      await api('POST', '/api/import', {
        source: document.getElementById('importSource').value,
        destination: document.getElementById('importDest').value,
        overwrite: document.getElementById('importOverwrite').checked,
        passphrase: document.getElementById('importPassphrase').value || null
      }, 'opsOut');
    }
  </script>
</body>
</html>
""";
}
