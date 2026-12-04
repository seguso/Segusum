import * as vscode from 'vscode';
import * as path from 'path';
import * as fs from 'fs';
import {
  LanguageClient, LanguageClientOptions, ServerOptions, TransportKind,
  Location as ProtocolLocation, WorkspaceEdit as ProtocolWorkspaceEdit
} from 'vscode-languageclient/node';

interface RunningClient {
  client: LanguageClient;
  root: string;
  watcher: vscode.FileSystemWatcher;
  folder: vscode.WorkspaceFolder;
}
const clients = new Map<string, Promise<RunningClient | undefined>>();
let output: vscode.OutputChannel;
let status: vscode.StatusBarItem;
let stopping = false;
function log(message: string) { output?.appendLine('[' + new Date().toISOString() + '] ' + message); }
function inside(root: string, file: string): boolean {
  const relative = path.relative(root, file);
  return relative !== '..' && !relative.startsWith('..' + path.sep) && !path.isAbsolute(relative);
}
function isGenerated(file: string): boolean {
  return file.split(/[\\/]/).some(part => ['bin', 'obj', 'node_modules', '.git'].includes(part.toLowerCase()));
}
async function discoverProject(folder: vscode.WorkspaceFolder): Promise<string | undefined> {
  const files = await vscode.workspace.findFiles(new vscode.RelativePattern(folder, '**/*.csproj'), '**/{bin,obj,node_modules}/**');
  const segs = await vscode.workspace.findFiles(new vscode.RelativePattern(folder, '**/*.seg'), '**/{bin,obj,node_modules}/**');
  return files.filter(file => segs.some(seg => inside(path.dirname(file.fsPath), seg.fsPath)))
    .sort((a, b) => a.fsPath.localeCompare(b.fsPath))[0]?.fsPath;
}
function dirtyCSharp(root: string): boolean {
  return vscode.workspace.textDocuments.some(doc =>
    doc.uri.scheme === 'file' && doc.isDirty && doc.languageId === 'csharp' && inside(root, doc.uri.fsPath));
}
function openVersions(root: string): Map<string, number> {
  return new Map(vscode.workspace.textDocuments.filter(doc =>
    doc.uri.scheme === 'file' && inside(root, doc.uri.fsPath) &&
    (doc.languageId === 'segusum' || doc.languageId === 'csharp'))
    .map(doc => [doc.uri.toString(), doc.version]));
}
function versionsMatch(root: string, original: Map<string, number>): boolean {
  const current = openVersions(root);
  return current.size === original.size && [...original].every(([uri, version]) => current.get(uri) === version);
}
function canRefactor(root: string): boolean {
  if (!dirtyCSharp(root)) return true;
  void vscode.window.showWarningMessage('Save modified C# documents before Segusum rename or Find References. Unsaved .seg documents are supported.');
  return false;
}

async function startClient(context: vscode.ExtensionContext, folder: vscode.WorkspaceFolder): Promise<RunningClient | undefined> {
  const project = await discoverProject(folder);
  if (!project || stopping) return undefined;
  const root = path.dirname(project);
  const configured = vscode.workspace.getConfiguration('segusum', folder.uri).get<string>('languageServerPath');
  const dll = configured || context.asAbsolutePath(path.join('server', 'Segusum.Tooling.Host.dll'));
  if (!fs.existsSync(dll)) throw new Error('LSP host not found: ' + dll + '. Run Build & Install Segusum VSIX.');
  const serverOptions: ServerOptions = {
    command: 'dotnet', args: [dll, '--lsp'], transport: TransportKind.stdio,
    options: { cwd: root }
  };
  const watcher = vscode.workspace.createFileSystemWatcher(new vscode.RelativePattern(folder, '**/{*.seg,*.cs,*.csproj,*.props,*.targets,*.sln,*.slnx,global.json,NuGet.Config,nuget.config,packages.lock.json}'));
  // LanguageClient owns document open/change/close synchronization, native
  // providers, process lifecycle, JSON-RPC framing and cancellation.
  const options: LanguageClientOptions = {
    documentSelector: [{ scheme: 'file', language: 'segusum', pattern: root.replace(/\\/g, '/') + '/**/*.seg' }],
    workspaceFolder: folder,
    initializationOptions: { projectPath: project },
    synchronize: { fileEvents: watcher },
    outputChannel: output,
    middleware: {
      provideRenameEdits: async (document, position, newName, token, next) => {
        if (!canRefactor(root)) return null;
        const before = openVersions(root);
        const edit = await next(document, position, newName, token);
        if (!versionsMatch(root, before) || dirtyCSharp(root)) {
          void vscode.window.showWarningMessage('Documents changed during Segusum rename. Retry the operation.');
          return null;
        }
        return edit;
      },
      provideReferences: async (document, position, context, token, next) => {
        if (!canRefactor(root)) return [];
        return next(document, position, context, token);
      }
    }
  };
  const client = new LanguageClient('segusum', 'Segusum DSL', serverOptions, options);
  try {
    status.text = 'Segusum: Loading';
    log('Starting LSP host=' + dll + ' project=' + project);
    await client.start();
    if (stopping) {
      await client.stop();
      watcher.dispose();
      return undefined;
    }
    status.text = 'Segusum: Ready';
    status.tooltip = project;
    log('LSP ready project=' + project);
    return { client, root, watcher, folder };
  } catch (error) {
    watcher.dispose();
    try { await client.stop(); } catch { /* start failed */ }
    throw error;
  }
}
function clientFor(context: vscode.ExtensionContext, document: vscode.TextDocument): Promise<RunningClient | undefined> {
  if (stopping || document.uri.scheme !== 'file' || isGenerated(document.uri.fsPath)) return Promise.resolve(undefined);
  const folder = vscode.workspace.getWorkspaceFolder(document.uri);
  if (!folder) return Promise.resolve(undefined);
  const key = folder.uri.toString();
  const existing = clients.get(key);
  if (existing) return existing;
  const starting = startClient(context, folder).catch(error => {
    clients.delete(key);
    status.text = 'Segusum: Error';
    status.tooltip = String(error);
    log(String(error));
    void vscode.window.showErrorMessage('Segusum LSP failed: ' + error);
    return undefined;
  });
  clients.set(key, starting);
  return starting;
}
async function stopClient(promise: Promise<RunningClient | undefined>): Promise<void> {
  const running = await promise;
  if (!running) return;
  try { await running.client.stop(); } finally { running.watcher.dispose(); }
}
function params(editor: vscode.TextEditor) {
  return {
    textDocument: { uri: editor.document.uri.toString() },
    position: { line: editor.selection.active.line, character: editor.selection.active.character }
  };
}

export async function activate(context: vscode.ExtensionContext) {
  stopping = false;
  output = vscode.window.createOutputChannel('Segusum');
  status = vscode.window.createStatusBarItem(vscode.StatusBarAlignment.Left, 100);
  status.text = 'Segusum: Idle'; status.show();
  context.subscriptions.push(output, status);
  log('Segusum DSL 0.1.7 — concurrent semantic snapshots');
  const prewarm = (document: vscode.TextDocument) => {
    if (document.languageId === 'segusum') void clientFor(context, document);
  };
  context.subscriptions.push(vscode.workspace.onDidOpenTextDocument(prewarm));
  context.subscriptions.push(vscode.workspace.onDidChangeWorkspaceFolders(event => {
    for (const folder of event.removed) {
      const key = folder.uri.toString();
      const existing = clients.get(key);
      clients.delete(key);
      if (existing) void stopClient(existing).catch(error => log(String(error)));
    }
    for (const document of vscode.workspace.textDocuments) prewarm(document);
  }));
  // Native providers are registered only for Segusum. Preserve the explicit
  // cross-language commands for C# without replacing the C# extension.
  context.subscriptions.push(vscode.commands.registerCommand('segusum.findAllReferences', async () => {
    const editor = vscode.window.activeTextEditor;
    if (!editor) return;
    try {
      const running = await clientFor(context, editor.document);
      if (!running || !canRefactor(running.root)) return;
      if (editor.document.languageId === 'segusum') {
        await vscode.commands.executeCommand('editor.action.referenceSearch.trigger');
        return;
      }
      const result = await vscode.window.withProgress({
        location: vscode.ProgressLocation.Notification, title: 'Segusum references', cancellable: true
      }, (_progress, token) => running.client.sendRequest<ProtocolLocation[] | null>(
        'textDocument/references', { ...params(editor), context: { includeDeclaration: true } }, token));
      const locations = (result ?? []).map(item => running.client.protocol2CodeConverter.asLocation(item));
      await vscode.commands.executeCommand('editor.action.showReferences', editor.document.uri, editor.selection.active, locations);
    } catch (error) { log(String(error)); void vscode.window.showErrorMessage('Segusum references failed: ' + error); }
  }));
  context.subscriptions.push(vscode.commands.registerCommand('segusum.renameSymbol', async () => {
    const editor = vscode.window.activeTextEditor;
    if (!editor) return;
    try {
      const running = await clientFor(context, editor.document);
      if (!running || !canRefactor(running.root)) return;
      if (editor.document.languageId === 'segusum') {
        await vscode.commands.executeCommand('editor.action.rename');
        return;
      }
      const newName = await vscode.window.showInputBox({ prompt: 'New symbol name' });
      if (!newName) return;
      const before = openVersions(running.root);
      const result = await vscode.window.withProgress({
        location: vscode.ProgressLocation.Notification, title: 'Segusum rename', cancellable: true
      }, (_progress, token) => running.client.sendRequest<ProtocolWorkspaceEdit | null>(
        'textDocument/rename', { ...params(editor), newName }, token));
      if (!result) return;
      const edit = await running.client.protocol2CodeConverter.asWorkspaceEdit(result);
      if (!versionsMatch(running.root, before) || dirtyCSharp(running.root)) {
        void vscode.window.showWarningMessage('Documents changed during Segusum rename. Retry the operation.');
        return;
      }
      await vscode.workspace.applyEdit(edit);
    } catch (error) { log(String(error)); void vscode.window.showErrorMessage('Segusum rename failed: ' + error); }
  }));
  for (const document of vscode.workspace.textDocuments) prewarm(document);
  const active = vscode.window.activeTextEditor?.document;
  if (active && (active.languageId === 'segusum' || active.languageId === 'csharp'))
    await clientFor(context, active);
}
export async function deactivate(): Promise<void> {
  stopping = true;
  const pending = [...clients.values()];
  clients.clear();
  await Promise.all(pending.map(stopClient));
}
