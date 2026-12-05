// Read-only protocol benchmark. No modifications to the consumer project.
import fs from 'node:fs';
import path from 'node:path';
import { spawn, spawnSync } from 'node:child_process';
import { performance } from 'node:perf_hooks';
import { fileURLToPath } from 'node:url';
import os from 'node:os';

const repo = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
const args = process.argv.slice(2);
const option = (name, fallback) => {
  const index = args.indexOf(name);
  if (index < 0) return fallback;
  if (!args[index + 1] || args[index + 1].startsWith('--')) throw new Error('Missing value for ' + name);
  return args[index + 1];
};
const defaultProject = ['Litgir', 'litgir'].map(name =>
  path.join(repo, '..', name, 'WebApiLitGir', 'WebApiLitGir.csproj')).find(p => fs.existsSync(p));
const projectArg = option('--project', defaultProject);
if (!projectArg) throw new Error('Litgir not found beside Segusum. Pass --project <WebApiLitGir.csproj>.');
const project = path.resolve(projectArg);
const source = path.resolve(option('--source', path.join(path.dirname(project), 'Gameplay', 'ActionHandlers.seg')));
const symbol = option('--symbol', null);
if (!symbol) throw new Error('Pass --symbol with a standalone call from the chosen consumer source.');
const build = args.includes('--build');
if (build && args.includes('--host')) throw new Error('--build and --host are mutually exclusive.');
const host = path.resolve(option('--host', path.join(repo, 'Segusum.Tooling.Host', 'bin', 'Benchmark', 'net8.0', 'Segusum.Tooling.Host.dll')));
const repeats = Number(option('--repeats', '5'));
if (!Number.isInteger(repeats) || repeats < 1 || repeats > 100) throw new Error('--repeats must be between 1 and 100');
for (const file of [project, source]) if (!fs.existsSync(file)) throw new Error('Missing file: ' + file);
if (build) {
  // A separate configuration isolates all project-reference outputs and
  // intermediates from the running VS Code Debug host.
  const built = spawnSync('dotnet', ['build', path.join(repo, 'Segusum.Tooling.Host', 'Segusum.Tooling.Host.csproj'), '--configuration', 'Benchmark'], { cwd: repo, stdio: 'inherit' });
  if (built.error) throw built.error;
  if (built.status !== 0) throw new Error('Tooling host build failed: ' + built.status);
}
if (!fs.existsSync(host)) throw new Error('Missing host: ' + host + '; build it or pass --build.');
// Match .NET File.ReadAllText, which consumes a UTF-8 BOM.
const disk = fs.readFileSync(source, 'utf8').replace(/^\uFEFF/, '');
const pattern = new RegExp('^\\s*' + symbol.replace(/[.*+?^${}()|[\]\\]/g, '\\$&') + '(?=\\s|$)', 'm');
function snapshot(text) {
  const match = pattern.exec(text);
  if (!match) throw new Error('Standalone call not found: ' + symbol);
  const offset = match.index + match[0].lastIndexOf(symbol);
  return { path: source, line: text.slice(0, offset).split('\n').length,
    column: offset - text.lastIndexOf('\n', offset - 1), text };
}
const saved = snapshot(disk);
// Shift all coordinates without changing the meaning of the source.
const dirty = snapshot('\n\n\n' + disk);
const git = (cwd, ...params) => {
  const r = spawnSync('git', params, { cwd, encoding: 'utf8' });
  return r.status === 0 ? r.stdout.trim() : null;
};
const report = {
  timestamp: new Date().toISOString(), project, source, symbol, repeats, host,
  hostBuildConfiguration: build ? 'Benchmark' : null,
  segusumCommit: git(repo, 'rev-parse', 'HEAD'),
  litgirCommit: git(path.dirname(project), 'rev-parse', 'HEAD'),
  segusumDirty: git(repo, 'status', '--porcelain', '--untracked-files=no'),
  litgirDirty: git(path.dirname(project), 'status', '--porcelain', '--untracked-files=no'),
  environment: { platform: process.platform, arch: process.arch, node: process.version, cpu: os.cpus()[0]?.model },
  calls: [], stderr: []
};
const child = spawn('dotnet', [host], { cwd: path.dirname(project), stdio: ['pipe', 'pipe', 'pipe'] });
const closed = new Promise(resolve => child.once('close', resolve));
let next = 1, stdout = '', fatal;
const pending = new Map();
function fail(error) {
  fatal = error;
  for (const entry of pending.values()) { clearTimeout(entry.timer); entry.reject(error); }
  pending.clear();
}
child.on('error', fail);
child.on('exit', (code, signal) => fail(new Error('Host exited: ' + code + ' / ' + signal)));
child.stdin.on('error', fail);
child.stderr.setEncoding('utf8');
child.stderr.on('data', chunk => report.stderr.push(chunk));
child.stdout.setEncoding('utf8');
child.stdout.on('data', chunk => {
  stdout += chunk;
  let end;
  while ((end = stdout.indexOf('\n')) >= 0) {
    const line = stdout.slice(0, end);
    stdout = stdout.slice(end + 1);
    if (!line.trim()) continue;
    let message;
    try { message = JSON.parse(line); } catch { fail(new Error('Invalid host JSON: ' + line)); return; }
    const entry = pending.get(message.id);
    if (!entry) continue;
    if (message.started) { entry.started ??= performance.now(); continue; }
    pending.delete(message.id);
    clearTimeout(entry.timer);
    entry.resolve({ message, started: entry.started, ended: performance.now() });
  }
});
async function call(label, method, params) {
  if (fatal) throw fatal;
  const id = next++, sent = performance.now();
  const response = await new Promise((resolve, reject) => {
    const timer = setTimeout(() => {
      pending.delete(id);
      reject(new Error('Timeout (including queue): ' + label));
    }, 120_000);
    pending.set(id, { resolve, reject, timer });
    child.stdin.write(JSON.stringify({ id, method, params }) + '\n');
  });
  const result = response.message.result;
  const row = { label, method, totalMs: response.ended - sent,
    queueMs: response.started == null ? null : response.started - sent,
    executionMs: response.started == null ? null : response.ended - response.started,
    error: response.message.error ?? null };
  if (method === 'definition') {
    row.definition = result ?? null;
    row.foundExpected = result?.displayName === symbol && Boolean(result?.path);
  } else if (method === 'completion' || method === 'references') {
    row.count = Array.isArray(result) ? result.length : null;
    if (method === 'references') row.references = result;
  } else row.result = result;
  report.calls.push(row);
  console.log(JSON.stringify(row));
  if (row.error) throw new Error(label + ': ' + JSON.stringify(row.error));
  return row;
}
try {
  await call('initialize', 'initialize', { projectPath: project });
  await call('cold definition', 'definition', saved);
  for (let i = 1; i <= repeats; i++) await call('warm definition ' + i, 'definition', saved);
  await call('warm completion', 'completion', saved);
  await call('dirty definition', 'definition', dirty);
  for (let i = 1; i <= repeats; i++) await call('warm dirty definition ' + i, 'definition', dirty);
  await call('dirty references', 'references', dirty);
  await call('disk definition after overlay', 'definition', saved);
  await call('invalidate', 'invalidate', {});
  await call('definition after invalidate', 'definition', saved);
  // Force a new overlay and queue a definition behind it. This exposes
  // head-of-line blocking without changing files on disk.
  const secondDirty = snapshot('\n' + dirty.text);
  await Promise.all([
    call('concurrent dirty completion', 'completion', secondDirty),
    call('concurrent definition', 'definition', secondDirty)
  ]);
  const warm = report.calls.filter(x => x.label.startsWith('warm definition ')).map(x => x.totalMs).sort((a,b) => a-b);
  report.warmDefinitionMedianMs = (warm[Math.floor((warm.length - 1)/2)] + warm[Math.floor(warm.length/2)]) / 2;
  report.missingDefinitions = report.calls.filter(x => x.method === 'definition' && !x.foundExpected).map(x => x.label);
  console.log('Missing definitions: ' + JSON.stringify(report.missingDefinitions));
  console.log('Warm definition median ms: ' + report.warmDefinitionMedianMs.toFixed(2));
} catch (error) {
  report.failure = String(error);
  console.error(error);
  process.exitCode = 1;
} finally {
  // Save raw host phase timings as well as end-to-end measurements.
  const destination = path.resolve(option('--report', path.join(os.tmpdir(), 'segusum-semantic-baseline-' + Date.now() + '.json')));
  if (child.exitCode == null && child.signalCode == null) child.kill();
  await closed;
  report.stderr = report.stderr.join('');
  report.definitionRoutes = {
    declarationIndex: (report.stderr.match(/route=declaration-index\b/g) ?? []).length,
    semanticFallback: (report.stderr.match(/route=semantic-fallback\b/g) ?? []).length
  };
  console.log('Definition routes: ' + JSON.stringify(report.definitionRoutes));
  fs.writeFileSync(destination, JSON.stringify(report, null, 2));
  console.log('Baseline report: ' + destination);
}
