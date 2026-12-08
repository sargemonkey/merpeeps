import assert from 'node:assert/strict';
import { spawn, spawnSync } from 'node:child_process';
import { mkdtempSync, readFileSync, writeFileSync, existsSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { argv } from 'node:process';

const repo = resolve(import.meta.dirname, '..');
const format = argv[2] ?? 'docx';
assert.ok(['docx', 'pptx'].includes(format), 'Expected docx or pptx.');
const cli = join(repo, 'src', 'Merpie.Cli', 'bin', 'Release', 'net10.0', 'merpie.dll');
const server = join(repo, 'src', 'Merpie.Mcp', 'bin', 'Release', 'net10.0', 'Merpie.Mcp.dll');
const work = mkdtempSync(join(tmpdir(), 'merpie-native-word-'));
const process = spawn('dotnet', [server], { stdio: ['pipe', 'pipe', 'pipe'] });
const pending = new Map();
let buffer = '', stderr = '';
process.stderr.on('data', data => { stderr += data; });
process.stdout.on('data', data => {
  buffer += data;
  while (buffer.includes('\n')) {
    const end = buffer.indexOf('\n'), line = buffer.slice(0, end).trim();
    buffer = buffer.slice(end + 1);
    if (!line) continue;
    const message = JSON.parse(line), waiter = pending.get(message.id);
    if (waiter) { clearTimeout(waiter.timer); pending.delete(message.id); waiter.resolve(message); }
  }
});
let next = 1;
function request(method, params) {
  const id = next++;
  return new Promise((resolve, reject) => {
    const timer = setTimeout(() => { pending.delete(id); reject(new Error('MCP timeout: ' + stderr)); }, 30000);
    pending.set(id, { resolve, timer });
    process.stdin.write(JSON.stringify({ jsonrpc: '2.0', id, method, params }) + '\n');
  });
}
try {
  await request('initialize', { protocolVersion: '2024-11-05', capabilities: {}, clientInfo: { name: 'word-test', version: '1' } });
  process.stdin.write('{"jsonrpc":"2.0","method":"notifications/initialized"}\n');
  const tools = (await request('tools/list')).result.tools;
  assert.ok(tools.some(t => t.name === 'merpie_' + format), 'MCP must expose native ' + format + ' export.');
  const sources = {
    flowchart: 'flowchart LR\nA[Start] --> B[Finish]\n',
    state: 'stateDiagram-v2\n[*] --> Ready\nReady --> Done\n',
    class: 'classDiagram\nclass A\nclass B\nA --> B\n',
    er: 'erDiagram\nA ||--o{ B : owns\nA {\nint id PK\n}\nB {\nint id PK\n}\n',
    sequence: 'sequenceDiagram\nClient->>Server: Request\nServer-->>Client: Ok\n',
    pie: 'pie\n"One":3\n"Two":1\n',
    gantt: 'gantt\nsection Build\nImplement :a,2026-01-05,2d\n',
    sankey: '---\nconfig:\n  sankey:\n    linkColor: gradient\n---\nsankey\nPower,Industry,3\n',
    zenuml: 'zenuml\nClient->Service.load()\n',
  };
  if (format === 'pptx') sources.routed =
    '---\nx-merpie:\n  spec: 1\n  layout:\n    nodes:\n      A: {x: 20, y: 30, w: 120, h: 50}\n      B: {x: 380, y: 130, w: 120, h: 50}\n    edges:\n      "A->B#0": {waypoints: [[240, 55], [240, 155]]}\n      "A->B#1": {waypoints: [[240, 71], [240, 155]]}\n---\nflowchart LR\nA[First] --> B[Second]\nA -.-> B\n';
  for (const [family, source] of Object.entries(sources)) {
    const input = join(work, family + '.mmd'), cliOut = join(work, family + '.cli.' + format), mcpOut = join(work, family + '.mcp.' + format);
    writeFileSync(input, source);
    const exported = spawnSync('dotnet', [cli, format, input, '--out', cliOut], { encoding: 'utf8' });
    assert.equal(exported.status, 0, exported.stderr);
    const response = await request('tools/call', { name: 'merpie_' + format, arguments: { path: input, outPath: mcpOut } });
    assert.equal(response.result?.isError ?? false, false, JSON.stringify(response));
    const result = JSON.parse(response.result.content[0].text);
    assert.equal(result.ok, true);
    if (family === 'routed') {
      assert.match(exported.stderr, /freeform.*will not auto-follow/);
      assert.ok(result.warnings.some(warning => /freeform.*will not auto-follow/.test(warning)));
    }
    for (const file of [cliOut, mcpOut]) {
      const bytes = readFileSync(file);
      assert.equal(bytes.subarray(0, 2).toString(), 'PK');
      assert.ok(bytes.length > 1000);
    }
    assert.equal(readFileSync(input, 'utf8'), source);
    console.log('ok native ' + format + ' CLI/MCP: ' + family);
  }
  const protectedSource = join(work, 'protected.mmd');
  writeFileSync(protectedSource, sources.flowchart);
  const overwrite = spawnSync('dotnet', [cli, format, protectedSource, '--out', protectedSource], { encoding: 'utf8' });
  assert.notEqual(overwrite.status, 0);
  assert.equal(readFileSync(protectedSource, 'utf8'), sources.flowchart);
  const rejected = await request('tools/call', { name: 'merpie_' + format, arguments: { path: protectedSource, outPath: protectedSource } });
  assert.equal(JSON.parse(rejected.result.content[0].text).ok, false);
  assert.equal(readFileSync(protectedSource, 'utf8'), sources.flowchart);
  const unsupported = join(work, 'unsupported.mmd'), output = join(work, 'unsupported.' + format);
  writeFileSync(unsupported, 'unknownDiagram\nA --> B\n');
  const failed = spawnSync('dotnet', [cli, format, unsupported, '--out', output], { encoding: 'utf8' });
  assert.notEqual(failed.status, 0);
  assert.equal(existsSync(output), false);
  const response = await request('tools/call', { name: 'merpie_' + format, arguments: { path: unsupported, outPath: output } });
  const result = JSON.parse(response.result.content[0].text);
  assert.equal(result.ok, false);
  assert.equal(existsSync(output), false);
  writeFileSync(output, 'KEEP EXISTING OUTPUT');
  spawnSync('dotnet', [cli, format, unsupported, '--out', output], { encoding: 'utf8' });
  assert.equal(readFileSync(output, 'utf8'), 'KEEP EXISTING OUTPUT');
  await request('tools/call', { name: 'merpie_' + format, arguments: { path: unsupported, outPath: output } });
  assert.equal(readFileSync(output, 'utf8'), 'KEEP EXISTING OUTPUT');
  console.log('NATIVE ' + format + ' HOSTS VERIFIED: all-family corpus, source unchanged, unsupported output not written.');
} finally {
  process.stdin.end(); process.kill();
  rmSync(work, { recursive: true, force: true });
}
