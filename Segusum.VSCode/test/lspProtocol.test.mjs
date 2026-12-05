// Real LSP stdio smoke test against a sibling Litgir checkout.
// Default: read-only virtual files. --disk-fixtures additionally creates
// one unique temporary .seg file and removes it in finally.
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
const gameSource = path.resolve(option('--source', path.join(root, 'Gameplay', 'ActionHandlers.seg')));
const consumerSymbol = option('--symbol', null);
const expectedDefinitionFile = option('--definition-file', null);
if (expectedDefinitionFile && !consumerSymbol) throw new Error('--definition-file requires --symbol');
const fixtureA = path.join(root, 'Gameplay', 'Lsp tranche3 caller test.seg');
const fixtureB = path.join(root, 'Gameplay', 'Lsp tranche3 definition test.seg');
assert.ok(!fs.existsSync(fixtureA) && !fs.existsSync(fixtureB), 'Fixture file names already exist on disk');
const reportPath = path.resolve(option('--report', path.join(os.tmpdir(), 'segusum-lsp-smoke-' + Date.now() + '.json')));
const diskFixture = path.join(root, 'Gameplay', 'Lsp tranche4 disk fixture ' + process.pid + '-' + Date.now() + '.seg');
let ownsDiskFixture = false;
const git = (cwd, ...params) => {
  const r = spawnSync('git', params, { cwd, encoding: 'utf8' });
  return r.status === 0 ? r.stdout.trim() : null;
};
const report = { project, host, segusumCommit: git(repo, 'rev-parse', 'HEAD'), litgirCommit: git(root, 'rev-parse', 'HEAD'),
  calls: [], checks: [], stderr: '', invalidation: {}, concurrency: {}, bindingCache: {} };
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
async function request(method, params = {}, options = {}) {
  const id = nextId++, start = performance.now();
  const response = await new Promise((resolve, reject) => {
    const timer = setTimeout(() => {
      pending.delete(id); reject(new Error('Timeout: ' + method));
    }, 120_000);
    pending.set(id, { resolve, reject, timer });
    try {
      send({ id, method, params });
      if (options.cancelImmediately) notify('$/cancelRequest', { id });
    }
    catch (error) { clearTimeout(timer); pending.delete(id); reject(error); }
  });
  const result = response.result;
  report.calls.push({ id, method, totalMs: performance.now() - start, error: response.error ?? null,
    ...(method === 'textDocument/completion' ? { count: result?.length } : { result }) });
  if (options.expectedError != null) {
    assert.equal(response.error?.code, options.expectedError, method + ' expected cancellation');
    return response.error;
  }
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
const countLog = pattern => (report.stderr.match(pattern) ?? []).length;
const reloadCount = () => countLog(/initialize phase=msbuild-project-opened/g);
const buildCount = () => countLog(/definitionIndex lsp buildMs=/g);
const semanticCount = () => countLog(/semanticWorkspace phase=binderBind/g);
const watched = (file, type) => notify('workspace/didChangeWatchedFiles', { changes: [{ uri: uri(file), type }] });
const saved = file => notify('textDocument/didSave', { textDocument: { uri: uri(file) } });
async function measuredDefinition(label, query) {
  const started = performance.now();
  const result = await request('textDocument/definition', query);
  report.invalidation[label] = performance.now() - started;
  return result;
}
const original = 'lspTranche3FixtureTarget';
const edited = 'lspTranche3FixtureMoved';
const renamed = 'lspTranche3FixtureRenamed';
const declarationText = name => 'world game\ndef ' + name + ' value: int ret int:\n    ret value\nend\n';
const callerText = name => 'world game\ndef lspTranche3FixtureCaller ret int:\n    ret (' + name + ' 1)\nend\n';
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

  // Optional external-consumer definition probe. Real symbols belong in
  // the consumer's local invocation, never in the public engine repository.
  if (consumerSymbol) {
    const text = fs.readFileSync(gameSource, 'utf8').replace(/^\uFEFF/, '');
    open(gameSource, 1, text);
    const definition = await request('textDocument/definition', at(gameSource, text, consumerSymbol));
    assert.ok(definition, 'Consumer symbol did not resolve');
    if (expectedDefinitionFile)
      assert.ok(fileURLToPath(definition.uri).endsWith(expectedDefinitionFile));
    check('consumer definition via LSP');
    close(gameSource);
  }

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

  // Duplicate, unchanged disk notifications must retain the complete cache.
  watched(gameSource, 2);
  watched(gameSource, 2);
  const afterInvalidate = await measuredDefinition('unchangedDslNotificationMs', at(fixtureA, movedA, edited));
  assert.deepEqual(afterInvalidate, moved);
  // stderr and stdout are separate streams: use the final report for exact
  // log counts after the host has exited, rather than a timing threshold.
  check('duplicate DSL notifications preserve open buffers');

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

  if (args.includes('--disk-fixtures')) {
    // Use a unique new file, never overwrite an existing game source. No
    // external file watcher is needed: deliver the same LSP notifications.
    const diskName = 'lspTranche4DiskFixtureTarget';
    const changedName = 'lspTranche4DiskFixtureChanged';
    const diskText = declarationText(diskName);
    const changedText = 'world game\n\n' + declarationText(changedName).split('\n').slice(1).join('\n');
    fs.writeFileSync(diskFixture, diskText, { flag: 'wx' });
    ownsDiskFixture = true;
    watched(diskFixture, 1);
    const a3 = callerText(diskName);
    change(fixtureA, 3, a3);
    const created = await measuredDefinition('createdDslFileMs', at(fixtureA, a3, diskName));
    assert.ok(created && sameFile(created.uri, diskFixture));
    check('new disk DSL file is indexed without reopening project');

    open(diskFixture, 1, diskText);
    change(diskFixture, 2, changedText);
    const a4 = callerText(changedName);
    change(fixtureA, 4, a4);
    const changedQuery = at(fixtureA, a4, changedName);
    const dirty = await measuredDefinition('dirtyDslFileMs', changedQuery);
    assert.ok(dirty && sameFile(dirty.uri, diskFixture));
    assert.equal(dirty.range.start.line, 2);
    // Warm both caches before the save. The save must not cause another bind.
    const refsBeforeSave = await request('textDocument/references', { ...changedQuery, context: { includeDeclaration: true } });
    assert.ok(refsBeforeSave.some(x => sameFile(x.uri, diskFixture)));
    fs.writeFileSync(diskFixture, changedText);
    saved(diskFixture);
    watched(diskFixture, 2);
    watched(diskFixture, 2);
    assert.deepEqual(await measuredDefinition('savedDslFileMs', changedQuery), dirty);
    assert.deepEqual(await request('textDocument/references', { ...changedQuery, context: { includeDeclaration: true } }), refsBeforeSave);
    close(diskFixture);
    assert.deepEqual(await measuredDefinition('closedSavedDslFileMs', changedQuery), dirty);
    check('saving and closing an already analyzed DSL buffer preserve results');

    // Closed-file edits are read from disk even if the buffer is not open.
    fs.writeFileSync(diskFixture, diskText);
    watched(diskFixture, 2);
    change(fixtureA, 5, a3);
    assert.deepEqual(await measuredDefinition('externallyChangedDslFileMs', at(fixtureA, a3, diskName)), created);
    fs.unlinkSync(diskFixture);
    ownsDiskFixture = false;
    watched(diskFixture, 3);
    assert.equal(await measuredDefinition('deletedDslFileMs', at(fixtureA, a3, diskName)), null);
    check('external DSL edits and deletion update closed-file index');

    // Restore the original dirty fixture query and force a structural reload
    // with an unchanged project-file notification, without editing the project.
    change(fixtureA, 6, movedA);
    watched(project, 2);
    assert.deepEqual(await measuredDefinition('structuralReloadMs', query), moved);
    check('structural change still reloads MSBuild and preserves open buffers');
  }

  if (args.includes('--concurrency')) {
    // Change the effective snapshot so completion must actually bind, not
    // merely query an existing semantic workspace.
    const coldA = movedA + '\n// tranche 5 cold snapshot\n';
    const baseVersion = args.includes('--disk-fixtures') ? 6 : 2;
    change(fixtureA, baseVersion + 1, coldA);
    const coldQuery = at(fixtureA, coldA, edited);
    assert.deepEqual(await request('textDocument/definition', coldQuery), moved);
    async function waitForSemanticStart(offset) {
      const start = performance.now();
      while (!report.stderr.slice(offset).includes('lspSemantic lane=start method=completion')) {
        if (fatal) throw fatal;
        if (performance.now() - start > 10_000) throw new Error('Completion did not start semantic work');
        await new Promise(resolve => setTimeout(resolve, 5));
      }
    }
    const start = performance.now();
    const logStart = report.stderr.length;
    const completionId = nextId;
    const slow = request('textDocument/completion', coldQuery);
    // Attach a rejection handler before waiting for a log on the other stream.
    void slow.catch(() => {});
    await waitForSemanticStart(logStart);
    const fastId = nextId;
    const fastStart = performance.now();
    const fast = await request('textDocument/definition', coldQuery);
    report.concurrency.definitionMs = performance.now() - fastStart;
    assert.deepEqual(fast, moved);
    assert.ok((await slow).some(x => x.label === edited));
    report.concurrency.totalMs = performance.now() - start;
    const slowCall = report.calls.find(x => x.id === completionId);
    const fastCall = report.calls.find(x => x.id === fastId);
    report.concurrency.completionMs = slowCall.totalMs;
    report.concurrency.definitionRespondedFirst = report.calls.indexOf(fastCall) < report.calls.indexOf(slowCall);
    assert.ok(report.concurrency.definitionRespondedFirst, 'Fast F12 must overtake the in-flight cold completion');
    check('fast definition overtakes an in-flight semantic completion');

    // Explicit LSP cancellation, including requests that have not started.
    await request('textDocument/completion', coldQuery, { cancelImmediately: true, expectedError: -32800 });
    assert.deepEqual(await request('textDocument/definition', coldQuery), moved);
    check('explicit request cancellation preserves host');

    // A real document change must cancel completion on the old snapshot.
    const newerA = coldA + '// obsolete completion snapshot\n';
    change(fixtureA, baseVersion + 2, newerA);
    const oldQuery = at(fixtureA, newerA, edited);
    assert.deepEqual(await request('textDocument/definition', oldQuery), moved);
    const cancelLogStart = report.stderr.length;
    const obsoleteId = nextId;
    const obsolete = request('textDocument/completion', oldQuery, { expectedError: -32800 });
    void obsolete.catch(() => {});
    await waitForSemanticStart(cancelLogStart);
    change(fixtureA, baseVersion + 3, movedA);
    assert.deepEqual(await request('textDocument/definition', query), moved);
    await obsolete;
    report.concurrency.obsoleteCompletionMs = report.calls.find(x => x.id === obsoleteId).totalMs;
    check('document change cancels obsolete semantic work; current F12 remains correct');

    const currentRefs = await request('textDocument/references', { ...query, context: { includeDeclaration: true } });
    assert.ok(currentRefs.some(x => sameFile(x.uri, fixtureA)));
    assert.ok(currentRefs.some(x => sameFile(x.uri, fixtureB)));
    const currentRename = await request('textDocument/rename', { ...query, newName: renamed });
    assert.equal(currentRename.documentChanges.find(x => sameFile(x.textDocument.uri, fixtureA)).textDocument.version, baseVersion + 3);
    assert.equal(currentRename.documentChanges.find(x => sameFile(x.textDocument.uri, fixtureB)).textDocument.version, 4);
    check('references and versioned rename remain coherent after cancellation');
  }

  if (args.includes('--binding-cache')) {
    // All these revisions change only a trailing comment. They force new
    // semantic work while keeping C# identities and completion names stable.
    const baseVersion = (args.includes('--disk-fixtures') ? 6 : 2) +
      (args.includes('--concurrency') ? 3 : 0);
    const expected = await request('textDocument/completion', query);
    const iterations = [];
    for (let i = 1; i <= 3; i++) {
      const current = movedA + '\n// tranche 6 binding cache revision ' + i + '\n';
      change(fixtureA, baseVersion + i, current);
      const position = at(fixtureA, current, edited);
      const start = performance.now();
      const names = await request('textDocument/completion', position);
      const elapsed = performance.now() - start;
      assert.deepEqual(names, expected);
      iterations.push({ completionMs: elapsed, count: names.length });
      assert.deepEqual(await request('textDocument/definition', position), moved);
      const refs = await request('textDocument/references', { ...position, context: { includeDeclaration: true } });
      assert.deepEqual(refs, references);
    }
    report.bindingCache.iterations = iterations;
    report.bindingCache.medianCompletionMs = iterations.map(x => x.completionMs).sort((a,b) => a-b)[1];
    check('completion and references remain identical across three fresh semantic snapshots');
  }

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
  report.invalidation.msbuildLoads = reloadCount();
  report.invalidation.dslOnlyRefreshes = countLog(/lspInvalidation route=dsl-only/g);
  report.invalidation.effectiveSnapshotReuses = countLog(/lspSnapshot route=reuse-effective-text/g);
  report.invalidation.indexBuilds = buildCount();
  report.invalidation.semanticBuilds = semanticCount();
  assert.equal(report.invalidation.msbuildLoads, args.includes('--disk-fixtures') ? 2 : 1,
    'Only initialization and the explicit structural change may open MSBuild');
  assert.ok(report.invalidation.dslOnlyRefreshes >= 1);
  if (args.includes('--disk-fixtures')) {
    assert.ok(report.invalidation.effectiveSnapshotReuses >= 2, 'Expected save/close reuse of the current text');
  }
  check('selective invalidation verified by actual MSBuild load count');
  if (args.includes('--concurrency')) {
    report.concurrency.fastLaneWhileSemanticActive = countLog(/lspQuery lane=fast[^\r\n]*activeSemantic=[1-9]\d*/g);
    assert.ok(report.concurrency.fastLaneWhileSemanticActive >= 1, 'Expected fast lane to run concurrently');
  }
  if (args.includes('--binding-cache')) {
    report.bindingCache.generatedCompilation = [...report.stderr.matchAll(/generatedSegusumTrees=(\d+)/g)]
      .map(x => ({ generatedTrees: Number(x[1]) }));
    report.bindingCache.binderProfiles = report.stderr.split(/\r?\n/).filter(x => x.startsWith('semanticWorkspace phase=binderBind '));
    if (report.bindingCache.generatedCompilation.some(x => x.generatedTrees === 0))
      console.warn('Generator output missing from Roslyn compilation; benchmark comparability needs investigation.');
  }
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
  if (ownsDiskFixture) {
    try { fs.unlinkSync(diskFixture); } catch (error) {
      report.cleanupFailure = String(error);
      report.passed = false;
      process.exitCode = 1;
    }
  }
  fs.writeFileSync(reportPath, JSON.stringify(report, null, 2));
  console.log('LSP smoke report: ' + reportPath);
}
