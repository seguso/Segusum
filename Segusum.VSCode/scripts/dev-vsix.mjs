import { execSync } from 'node:child_process';
import { cpSync, existsSync, mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url));
const readJson = path => JSON.parse(readFileSync(path, 'utf8'));
const writeJson = (path, value) => writeFileSync(path, JSON.stringify(value, null, 2) + '\n');
const run = (command, cwd = root) => execSync(command, { cwd, stdio: 'inherit' });

export function nextVersion(base, candidates) {
    const parse = value => {
        if (!/^\d+\.\d+\.\d+$/.test(value)) throw new Error('Invalid version: ' + value);
        const parts = value.split('.').map(Number);
        if (!parts.every(Number.isSafeInteger)) throw new Error('Invalid version: ' + value);
        return parts;
    };
    let max = parse(base);
    for (const candidate of candidates) {
        const parts = parse(candidate);
        for (let i = 0; i < 3; i++) {
            if (parts[i] === max[i]) continue;
            if (parts[i] > max[i]) max = parts;
            break;
        }
    }
    return [max[0], max[1], max[2] + 1].join('.');
}

function packageDev() {
    const manifest = readJson(join(root, 'package.json'));
    const installed = execSync('code --list-extensions --show-versions', { cwd: root, encoding: 'utf8' });
    const versions = [...installed.matchAll(/^seguso\.segusum-dsl@(\d+\.\d+\.\d+)\s*$/gim)].map(m => m[1]);
    for (const name of readdirSync(root)) {
        const match = /^segusum-dsl-(\d+\.\d+\.\d+)-dev\.vsix$/.exec(name);
        if (match) versions.push(match[1]);
    }
    // Include stale/locked directories that the CLI may no longer list.
    const extensions = join(process.env.USERPROFILE || process.env.HOME || '', '.vscode', 'extensions');
    if (existsSync(extensions)) {
        for (const name of readdirSync(extensions)) {
            const match = /^seguso\.segusum-dsl-(\d+\.\d+\.\d+)(?:\.|-|$)/i.exec(name);
            if (match) versions.push(match[1]);
        }
    }
    const version = nextVersion(manifest.version, versions);
    const filename = 'segusum-dsl-' + version + '-dev.vsix';
    const stage = mkdtempSync(join(tmpdir(), 'segusum-vsix-'));
    try {
        for (const name of ['package-lock.json', 'README.md', '.vscodeignore', 'out', 'server', 'node_modules']) {
            cpSync(join(root, name), join(stage, name), { recursive: true });
        }
        for (const name of ['LICENSE', 'LICENSE.md', 'LICENSE.txt']) {
            if (existsSync(join(root, name))) cpSync(join(root, name), join(stage, name));
        }
        if (!['LICENSE', 'LICENSE.md', 'LICENSE.txt'].some(name => existsSync(join(stage, name)))) {
            cpSync(join(root, '..', 'LICENSE'), join(stage, 'LICENSE'));
        }
        manifest.version = version;
        writeJson(join(stage, 'package.json'), manifest);
        const lock = readJson(join(stage, 'package-lock.json'));
        lock.version = version;
        lock.packages[''].version = version;
        writeJson(join(stage, 'package-lock.json'), lock);
        run('vsce package --out ' + filename, stage);
        cpSync(join(stage, filename), join(root, filename), { force: false, errorOnExist: true });
        console.log('Packaged ' + filename + ' (source manifests unchanged).');
        return filename;
    } finally {
        rmSync(stage, { recursive: true, force: true });
    }
}

if (process.argv[1] && fileURLToPath(import.meta.url) === process.argv[1]) {
    const mode = process.argv[2];
    if (!['build-install', 'package', 'install-latest'].includes(mode)) throw new Error('Unknown VSIX mode: ' + mode);
    if (mode === 'build-install') run('npm run build:dev');
    if (mode === 'install-latest') {
        const files = readdirSync(root).map(name => ({ name, match: /^segusum-dsl-(\d+\.\d+\.\d+)-dev\.vsix$/.exec(name) })).filter(x => x.match);
        files.sort((a, b) => {
            const av = a.match[1].split('.').map(Number), bv = b.match[1].split('.').map(Number);
            return bv[0] - av[0] || bv[1] - av[1] || bv[2] - av[2];
        });
        if (!files.length) throw new Error('No packaged development VSIX found.');
        run('code --install-extension ' + files[0].name + ' --force');
    } else {
        const filename = packageDev();
        if (mode === 'build-install') run('code --install-extension ' + filename + ' --force');
    }
}
