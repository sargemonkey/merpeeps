import assert from 'node:assert/strict';
import { spawn, execFileSync, spawnSync } from 'node:child_process';
import { mkdtempSync, readFileSync, writeFileSync, existsSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';

const repo = resolve(import.meta.dirname, '..');
const cli = join(repo, 'src', 'Merpeeps.Cli', 'bin', 'Release', 'net10.0', 'merpeeps.dll');
const server = join(repo, 'src', 'Merpeeps.Mcp', 'bin', 'Release', 'net10.0', 'Merpeeps.Mcp.dll');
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
  assert.ok(tools.some(t => t.name === 'merpeeps_docx'), 'MCP must expose native Word export.');
  const sources = {
    flowchart: 'flowchart LR\nA[Start] --> B[Finish]\n',
    state: 'stateDiagram-v2\n[*] --> Ready\nReady --> Done\n',
    class: 'classDiagram\nclass A\nclass B\nA --> B\n',
    er: 'erDiagram\nA ||--o{ B : owns\nA {\nint id PK\n}\nB {\nint id PK\n}\n',
  };
  for (const [family, source] of Object.entries(sources)) {
    const input = join(work, family + '.mmd'), cliOut = join(work, family + '.cli.docx'), mcpOut = join(work, family + '.mcp.docx');
    writeFileSync(input, source);
    execFileSync('dotnet', [cli, 'docx', input, '--out', cliOut], { stdio: ['ignore', 'pipe', 'pipe'] });
    const response = await request('tools/call', { name: 'merpeeps_docx', arguments: { path: input, outPath: mcpOut } });
    assert.equal(response.result?.isError ?? false, false, JSON.stringify(response));
    const result = JSON.parse(response.result.content[0].text);
    assert.equal(result.ok, true);
    for (const file of [cliOut, mcpOut]) {
      const bytes = readFileSync(file);
      assert.equal(bytes.subarray(0, 2).toString(), 'PK');
      assert.ok(bytes.length > 1000);
    }
    assert.equal(readFileSync(input, 'utf8'), source);
    console.log('ok native DOCX CLI/MCP: ' + family);
  }
  const unsupported = join(work, 'unsupported.mmd'), output = join(work, 'unsupported.docx');
  writeFileSync(unsupported, 'pie\n"One":1\n"Two":2\n');
  const failed = spawnSync('dotnet', [cli, 'docx', unsupported, '--out', output], { encoding: 'utf8' });
  assert.notEqual(failed.status, 0);
  assert.equal(existsSync(output), false);
  const response = await request('tools/call', { name: 'merpeeps_docx', arguments: { path: unsupported, outPath: output } });
  const result = JSON.parse(response.result.content[0].text);
  assert.equal(result.ok, false);
  assert.equal(existsSync(output), false);
  console.log('NATIVE WORD HOSTS VERIFIED: four families, source unchanged, unsupported output not written.');
} finally {
  process.stdin.end(); process.kill();
  rmSync(work, { recursive: true, force: true });
}
