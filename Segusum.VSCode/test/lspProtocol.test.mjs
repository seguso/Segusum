// Real LSP stdio smoke test against a sibling Litgir checkout.
// Two virtual .seg files are synchronized; nothing is written to the game.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';
import { spawn, spawnSync } from 'node:child_process';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { performance } from 'node:perf_hooks';

const repo = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
const args = process.argv.slice(2);
function option(name, fallback) {
  const i = args.indexOf(name);
  if (i < 0) return fallback;
  if (!args[i + 1] || args[i + 1].startsWith('--')) throw new Error('Missing value for ' + name);
  return args[i + 1];
}
const fallbackProject = ['Litgir', 'litgir'].map(x =>
  path.join(repo, '..', x, 'WebApiLitGir', 'WebApiLitGir.csproj')).find(x => fs.existsSync(x));
const projectArg = option('--project', fallbackProject);
if (!projectArg) throw new Error('Litgir not found; pass --project <WebApiLitGir.csproj>');
const project = path.resolve(projectArg);
const root = path.dirname(project);
const host = path.resolve(option('--host', path.join(repo, 'Segusum.Tooling.Host', 'bin', 'Benchmark', 'net8.0', 'Segusum.Tooling.Host.dll')));
if (args.includes('--build')) {
  if (args.includes('--host')) throw new Error('--build and --host are mutually exclusive');
  const build = spawnSync('dotnet', ['build', path.join(repo, 'Segusum.Tooling.Host', 'Segusum.Tooling.Host.csproj'), '--configuration', 'Benchmark'], { cwd: repo, stdio: 'inherit' });
  if (build.error) throw build.error;
  if (build.status !== 0) throw new Error('Host build failed: ' + build.status);
}
assert.ok(fs.existsSync(project), 'Missing project: ' + project);
assert.ok(fs.existsSync(host), 'Missing host: ' + host + '; run with --build');
const gameSource = path.join(root, 'Gameplay', 'ActionHandlers.seg');
const fixtureA = path.join(root, 'Gameplay', 'Lsp tranche3 caller test.seg');
const fixtureB = path.join(root, 'Gameplay', 'Lsp tranche3 definition test.seg');
assert.ok(!fs.existsSync(fixtureA) && !fs.existsSync(fixtureB), 'Fixture file names already exist on disk');
const reportPath = path.resolve(option('--report', path.join(os.tmpdir(), 'segusum-lsp-smoke-' + Date.now() + '.json')));
const git = (cwd, ...params) => {
  const r = spawnSync('git', params, { cwd, encoding: 'utf8' });
  return r.status === 0 ? r.stdout.trim() : null;
};
const report = { project, host, segusumCommit: git(repo, 'rev-parse', 'HEAD'), litgirCommit: git(root, 'rev-parse', 'HEAD'),
  calls: [], checks: [], stderr: '' };
const child = spawn('dotnet', [host, '--lsp'], { cwd: root, stdio: ['pipe', 'pipe', 'pipe'] });
let buffer = Buffer.alloc(0), nextId = 1, fatal;
const pending = new Map();
const closed = new Promise(resolve => child.once('close', resolve));
function fail(error) {
  fatal = error;
  for (const p of pending.values()) { clearTimeout(p.timer); p.reject(error); }
  pending.clear();
}
child.on('error', fail);
child.on('exit', (code, signal) => fail(new Error('Host exited: ' + code + ' / ' + signal)));
child.stdin.on('error', fail);
child.stderr.setEncoding('utf8');
child.stderr.on('data', chunk => { report.stderr += chunk; });
child.stdout.on('data', chunk => {
  buffer = Buffer.concat([buffer, chunk]);
  while (true) {
    const end = buffer.indexOf('\r\n\r\n');
    if (end < 0) return;
    const match = /^Content-Length:\s*(\d+)\s*$/im.exec(buffer.subarray(0, end).toString('ascii'));
    if (!match) { fail(new Error('Invalid LSP header')); return; }
    const length = Number(match[1]);
    if (buffer.length < end + 4 + length) return;
    let message;
    try { message = JSON.parse(buffer.subarray(end + 4, end + 4 + length).toString('utf8')); }
    catch (error) { fail(error); return; }
    buffer = buffer.subarray(end + 4 + length);
    const p = pending.get(message.id);
    if (!p) continue;
    pending.delete(message.id);
    clearTimeout(p.timer);
    p.resolve(message);
  }
});
function send(message) {
  if (fatal) throw fatal;
  const body = Buffer.from(JSON.stringify({ jsonrpc: '2.0', ...message }), 'utf8');
  child.stdin.write(Buffer.concat([Buffer.from('Content-Length: ' + body.length + '\r\n\r\n', 'ascii'), body]));
}
function notify(method, params = {}) { send({ method, params }); }
async function request(method, params = {}) {
  const id = nextId++, start = performance.now();
  const response = await new Promise((resolve, reject) => {
    const timer = setTimeout(() => {
      pending.delete(id); reject(new Error('Timeout: ' + method));
    }, 120_000);
    pending.set(id, { resolve, reject, timer });
    try { send({ id, method, params }); }
    catch (error) { clearTimeout(timer); pending.delete(id); reject(error); }
  });
  const result = response.result;
  report.calls.push({ method, totalMs: performance.now() - start, error: response.error ?? null,
    ...(method === 'textDocument/completion' ? { count: result?.length } : { result }) });
  if (response.error) throw new Error(method + ': ' + JSON.stringify(response.error));
  return result;
}
const uri = file => pathToFileURL(file).href;
const normalized = file => process.platform === 'win32' ? path.resolve(file).toLowerCase() : path.resolve(file);
const sameFile = (fileUri, file) => normalized(fileURLToPath(fileUri)) === normalized(file);
const open = (file, version, text) => notify('textDocument/didOpen', { textDocument: { uri: uri(file), languageId: 'segusum', version, text } });
const change = (file, version, text) => notify('textDocument/didChange', { textDocument: { uri: uri(file), version }, contentChanges: [{ text }] });
const close = file => notify('textDocument/didClose', { textDocument: { uri: uri(file) } });
function at(file, text, name) {
  const offset = text.lastIndexOf(name);
  assert.ok(offset >= 0, 'Token not found: ' + name);
  const before = text.slice(0, offset);
  return { textDocument: { uri: uri(file) }, position: { line: before.split('\n').length - 1, character: offset - before.lastIndexOf('\n') - 1 } };
}
function check(label) { report.checks.push(label); console.log('PASS ' + label); }
const original = 'lspTranche3FixtureTarget';
const edited = 'lspTranche3FixtureMoved';
const renamed = 'lspTranche3FixtureRenamed';
const declarationText = name => 'world game\ndef ' + name + ' value: int ret int:\n    ret value\nend\n';
const callerText = name => 'world game\ndef lspTranche3FixtureCaller ret int:\n    ret ' + name + ' 1\nend\n';
try {
  const initialized = await request('initialize', {
    processId: process.pid, rootUri: uri(root), capabilities: { general: { positionEncodings: ['utf-16'] } },
    initializationOptions: { projectPath: project }
  });
  assert.equal(initialized.capabilities.textDocumentSync.change, 1);
  assert.equal(initialized.capabilities.positionEncoding, 'utf-16');
  assert.equal(initialized.capabilities.renameProvider, true);
  notify('initialized');
  check('LSP initialize and advertised capabilities');

  // Baseline Litgir definition through the actual LSP transport.
  const text = fs.readFileSync(gameSource, 'utf8').replace(/^\uFEFF/, '');
  const real = 'attraversanoForestaEdIncontranoTilly';
  open(gameSource, 1, text);
  const definition = await request('textDocument/definition', at(gameSource, text, real));
  assert.ok(definition && fileURLToPath(definition.uri).endsWith('worldBeforeRoomChange.cs'));
  check('real Litgir definition via LSP');
  close(gameSource);

  open(fixtureA, 1, callerText(original));
  open(fixtureB, 1, declarationText(original));
  const first = await request('textDocument/definition', at(fixtureA, callerText(original), original));
  assert.ok(sameFile(first.uri, fixtureB));
  assert.equal(first.range.start.line, 1);
  check('two new unsaved documents resolve across files');

  const movedA = 'world game\n// prova è 😀\n\n' + callerText(edited).split('\n').slice(1).join('\n');
  const movedB = 'world game\n\n\n' + declarationText(edited).split('\n').slice(1).join('\n');
  change(fixtureA, 2, movedA);
  change(fixtureB, 4, movedB);
  change(fixtureB, 3, declarationText(original)); // stale update must be ignored
  const moved = await request('textDocument/definition', at(fixtureA, movedA, edited));
  assert.ok(sameFile(moved.uri, fixtureB));
  assert.equal(moved.range.start.line, 3);
  assert.equal(moved.range.start.character, 4);
  check('both dirty buffers used; stale version ignored; UTF-8 framing');

  // Coalesced file-watch invalidation must retain open documents.
  notify('workspace/didChangeWatchedFiles', { changes: [{ uri: uri(gameSource), type: 2 }] });
  const afterInvalidate = await request('textDocument/definition', at(fixtureA, movedA, edited));
  assert.deepEqual(afterInvalidate, moved);
  check('open buffers survive a disk workspace reload');

  const query = at(fixtureA, movedA, edited);
  const references = await request('textDocument/references', { ...query, context: { includeDeclaration: true } });
  assert.ok(references.some(x => sameFile(x.uri, fixtureA)));
  assert.ok(references.some(x => sameFile(x.uri, fixtureB)));
  const uses = await request('textDocument/references', { ...query, context: { includeDeclaration: false } });
  assert.ok(uses.some(x => sameFile(x.uri, fixtureA)));
  assert.ok(!uses.some(x => sameFile(x.uri, fixtureB)));
  check('references includeDeclaration respected across both buffers');

  const completions = await request('textDocument/completion', query);
  assert.ok(completions.some(x => x.label === edited));
  check('completion sees current unsaved declaration');

  const rename = await request('textDocument/rename', { ...query, newName: renamed });
  const aEdits = rename.documentChanges.find(x => sameFile(x.textDocument.uri, fixtureA));
  const bEdits = rename.documentChanges.find(x => sameFile(x.textDocument.uri, fixtureB));
  assert.equal(aEdits.textDocument.version, 2);
  assert.equal(bEdits.textDocument.version, 4);
  assert.ok(aEdits.edits.some(x => x.newText === renamed && x.range.start.line === 4));
  assert.ok(bEdits.edits.some(x => x.newText === renamed && x.range.start.line === 3));
  assert.equal(rename.documentChanges.length, 2);
  check('rename returns versioned edits for both files (not applied)');

  close(fixtureB);
  const gone = await request('textDocument/definition', query);
  assert.equal(gone, null);
  close(fixtureA);
  assert.equal(await request('textDocument/definition', query), null);
  assert.ok(!fs.existsSync(fixtureA) && !fs.existsSync(fixtureB));
  check('closing unsaved new documents removes them from semantic scope');
  await request('shutdown');
  notify('exit');
  child.stdin.end();
  await closed;
  assert.equal(child.exitCode, 0);
  report.passed = true;
  console.log('LSP smoke test passed (' + report.checks.length + ' checks)');
} catch (error) {
  report.passed = false;
  report.failure = String(error);
  console.error(error);
  process.exitCode = 1;
} finally {
  if (child.exitCode == null && child.signalCode == null) child.kill();
  await closed;
  fs.writeFileSync(reportPath, JSON.stringify(report, null, 2));
  console.log('LSP smoke report: ' + reportPath);
}
