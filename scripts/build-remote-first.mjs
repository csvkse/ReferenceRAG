#!/usr/bin/env node
/**
 * ReferenceRAG 远端优先构建入口（参考 LWT scripts/build-remote-first.mjs）。
 *
 * 用法：
 *   node scripts/build-remote-first.mjs --check-only [--auto-start]
 *   node scripts/build-remote-first.mjs --profile remote --rid linux-musl-x64 [--auto-start]
 *   node scripts/build-remote-first.mjs --allow-local --local-reason "<原因>" --profile remote
 */
import fs from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const REPO_ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const DEFAULT_CONFIG = path.join(REPO_ROOT, 'scripts', 'remote-build-nodes.json');

export const EXIT_OK = 0;
export const EXIT_REMOTE_FAILED = 1;
export const EXIT_USAGE = 2;
export const EXIT_ASK_USER_LOCAL = 3;

function parseArgs(argv) {
  const args = {
    checkOnly: false,
    autoStart: process.env.LWT_REMOTE_BUILD_AUTO_START === '1',
    allowLocal: process.env.LWT_ALLOW_LOCAL_BUILD === '1',
    localReason: process.env.LWT_LOCAL_BUILD_REASON || '',
    profile: 'remote',
    rid: 'linux-musl-x64',
    priority: (process.env.LWT_REMOTE_BUILD_PRIORITY || '').split(',').map((s) => s.trim()).filter(Boolean),
    requireTags: ['sdk-dotnet'],
    waitSec: 300
  };
  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (a === '--check-only') args.checkOnly = true;
    else if (a === '--auto-start') args.autoStart = true;
    else if (a === '--allow-local') args.allowLocal = true;
    else if (a === '--local-reason' && argv[i + 1]) args.localReason = argv[++i];
    else if (a === '--profile' && argv[i + 1]) args.profile = argv[++i];
    else if (a === '--rid' && argv[i + 1]) args.rid = argv[++i];
    else if (a === '--priority' && argv[i + 1]) {
      args.priority = argv[++i].split(',').map((s) => s.trim()).filter(Boolean);
    } else if (a === '--require-tag' && argv[i + 1]) {
      args.requireTags.push(argv[++i]);
    } else if (a === '--wait' && argv[i + 1]) {
      args.waitSec = Number.parseInt(argv[++i], 10) || 300;
    } else if (a === '--help' || a === '-h') {
      console.log('Usage: node scripts/build-remote-first.mjs [--check-only] [--auto-start] [--profile remote|cpu|universal|nvidia] [--rid linux-musl-x64]');
      process.exit(EXIT_OK);
    }
  }
  return args;
}

function parseEnvFile(filePath) {
  const out = {};
  if (!fs.existsSync(filePath)) return out;
  for (const raw of fs.readFileSync(filePath, 'utf8').split(/\r?\n/)) {
    const line = raw.trim();
    if (!line || line.startsWith('#')) continue;
    const eq = line.indexOf('=');
    if (eq <= 0) continue;
    const key = line.slice(0, eq).trim();
    let val = line.slice(eq + 1).trim();
    if ((val.startsWith('"') && val.endsWith('"')) || (val.startsWith("'") && val.endsWith("'"))) {
      val = val.slice(1, -1);
    }
    out[key] = val;
  }
  return out;
}

function sortNodes(nodes, overrideOrder = []) {
  const rank = new Map(overrideOrder.map((id, idx) => [id.toLowerCase(), idx]));
  return (nodes || [])
    .filter((n) => n && n.enabled !== false)
    .slice()
    .sort((a, b) => {
      const ra = rank.has(a.id.toLowerCase()) ? rank.get(a.id.toLowerCase()) : Number.MAX_SAFE_INTEGER;
      const rb = rank.has(b.id.toLowerCase()) ? rank.get(b.id.toLowerCase()) : Number.MAX_SAFE_INTEGER;
      if (ra !== rb) return ra - rb;
      return (Number(a.priority) || 1000) - (Number(b.priority) || 1000);
    });
}

async function probeNode(node, autoStart) {
  const envPath = path.resolve(REPO_ROOT, node.agentEnvFile || '');
  if (!fs.existsSync(envPath)) {
    return { node, ok: false, reason: `缺少凭据文件: ${node.agentEnvFile}` };
  }
  const env = parseEnvFile(envPath);
  const baseUrl = (env.LWT_URL || env.LWT_BASE_URL || env.REMOTE_URL || '').replace(/\/+$/, '');
  const apiKey = env.LWT_API_KEY || env.API_KEY || '';
  if (!baseUrl) {
    return { node, ok: false, reason: 'agentEnvFile 缺少 LWT_URL' };
  }
  const headers = apiKey ? { 'X-API-Key': apiKey } : {};

  try {
    const healthRes = await fetch(`${baseUrl}/health`, { signal: AbortSignal.timeout(4000) });
    if (!healthRes.ok) {
      return { node, ok: false, reason: `宿主健康检查失败 (HTTP ${healthRes.status})` };
    }
    let rbRes = await fetch(`${baseUrl}/plugins/remote-build/health`, {
      headers,
      signal: AbortSignal.timeout(4000)
    });
    if (rbRes.status === 503 && autoStart) {
      await fetch(`${baseUrl}/api/Plugins/remote-build/Start`, {
        method: 'POST',
        headers,
        signal: AbortSignal.timeout(8000)
      }).catch(() => {});
      await new Promise((r) => setTimeout(r, 2000));
      rbRes = await fetch(`${baseUrl}/plugins/remote-build/health`, {
        headers,
        signal: AbortSignal.timeout(4000)
      });
    }
    if (!rbRes.ok) {
      return { node, ok: false, reason: `remote-build 插件不可用 (HTTP ${rbRes.status})` };
    }
    // 容器 SDK 构建节点依赖 container-ssh 托管的 2222 端口 sshd；探测失败时自动尝试拉起，避免构建阶段 connection refused
    if (String(node.hostId || '').endsWith('-sdk')) {
      let sshRes = await fetch(`${baseUrl}/plugins/container-ssh/health`, {
        headers,
        signal: AbortSignal.timeout(3000)
      }).catch(() => ({ ok: false, status: 0 }));
      if (!sshRes.ok) {
        await fetch(`${baseUrl}/api/Plugins/container-ssh/Start`, {
          method: 'POST',
          headers,
          signal: AbortSignal.timeout(8000)
        }).catch(() => {});
        await new Promise((r) => setTimeout(r, 1500));
      }
    }
    return { node, ok: true, baseUrl, envPath };
  } catch (err) {
    return { node, ok: false, reason: `连接失败: ${err.message}` };
  }
}

async function main() {
  const args = parseArgs(process.argv.slice(2));
  const cfg = JSON.parse(fs.readFileSync(DEFAULT_CONFIG, 'utf8'));
  const candidates = sortNodes(cfg.nodes, args.priority).filter((n) => {
    const tags = new Set((n.tags || []).map((t) => t.toLowerCase()));
    return args.requireTags.every((t) => tags.has(t.toLowerCase()));
  });

  const results = [];
  let winner = null;
  for (const node of candidates) {
    const res = await probeNode(node, args.autoStart);
    results.push(res);
    console.log(`[RR-RemoteFirst] 探测 ${node.id} (priority=${node.priority}): ${res.ok ? 'OK' : `UNAVAILABLE (${res.reason})`}`);
    if (res.ok && !winner) {
      winner = res;
      if (!args.checkOnly) break;
    }
  }

  if (args.checkOnly) {
    if (winner) {
      console.log(`[RR-RemoteFirst] 首选可用远端节点: ${winner.node.id} (${winner.baseUrl})`);
      process.exit(EXIT_OK);
    }
    console.error('[RR-RemoteFirst] 无可用远端构建节点（Fail-Closed，严禁静默回退本地）。');
    process.exit(EXIT_ASK_USER_LOCAL);
  }

  if (!winner) {
    if (args.allowLocal && args.localReason) {
      console.warn(`[RR-RemoteFirst] 已获许可回退本地构建: ${args.localReason}`);
      const r = spawnSync('dotnet', [
        'publish', 'Host/ReferenceRAG.WebHost/ReferenceRAG.WebHost.csproj',
        '-c', 'Release', '-r', args.rid, '--self-contained', 'false',
        `-p:GpuBackend=${args.profile}`,
        '-o', `scratch/publish-${args.profile}-${args.rid}`
      ], { cwd: REPO_ROOT, stdio: 'inherit' });
      process.exit(r.status ?? EXIT_REMOTE_FAILED);
    }
    console.error('[RR-RemoteFirst] 所有远端节点均不可用，拒绝静默回退本地（退出码 3）。');
    process.exit(EXIT_ASK_USER_LOCAL);
  }

  const lwtRb = path.resolve(REPO_ROOT, cfg.lwtRepoPath || '../WebToolForLinux', 'plugins', 'remote-build', 'lwt-rb');
  if (!fs.existsSync(lwtRb)) {
    console.error(`[RR-RemoteFirst] 未找到 lwt-rb: ${lwtRb}`);
    process.exit(EXIT_REMOTE_FAILED);
  }

  console.log(`[RR-RemoteFirst] 派发远端构建 -> ${winner.node.id} (profile=${args.profile}, rid=${args.rid})`);
  const envVars = parseEnvFile(winner.envPath);
  const r = spawnSync(lwtRb, [
    'build',
    '--project', winner.node.projectId,
    '--mode', winner.node.mode || 'direct_tar',
    '--dir', REPO_ROOT,
    '--wait', String(args.waitSec)
  ], {
    cwd: REPO_ROOT,
    env: {
      ...process.env,
      LWT_URL: envVars.LWT_URL || winner.baseUrl,
      LWT_API_KEY: envVars.LWT_API_KEY || ''
    },
    stdio: 'inherit'
  });
  process.exit(r.status ?? EXIT_REMOTE_FAILED);
}

main().catch((err) => {
  console.error('[RR-RemoteFirst] 未捕获异常:', err.message);
  process.exit(EXIT_REMOTE_FAILED);
});
