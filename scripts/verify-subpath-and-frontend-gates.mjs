#!/usr/bin/env node
/**
 * ReferenceRAG 子路径反代与前端工作台通用静态门禁（零外部依赖）
 *
 * 门禁规则：
 * 1. GATE-SUBPATH-INDEX-HTML       : index.html 禁止裸根绝对静态资源引用，且 importmap 须声明目录前缀映射
 * 2. GATE-SUBPATH-API-HUB-SWAGGER  : app/ 与 core/ 禁止在网络调用中硬编码 '/api/'、'/hubs/'、'/swagger/'
 * 3. GATE-ROUTER-SUBPATH-BASE      : router/index.js 的 createWebHistory 必须传入 APP_BASE_PATH
 * 4. GATE-DRAWER-RESPONSIVE-WIDTH  : *Drawer.js 禁止固定像素宽度，须使用 min(..., 100vw)
 */

import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __filename = fileURLToPath(import.meta.url);
const __dirname = path.dirname(__filename);
const REPO_ROOT = path.resolve(__dirname, '..');
const WWWROOT = path.join(REPO_ROOT, 'Business', 'ReferenceRAG.Business', 'wwwroot');

const violations = [];

function addViolation(gate, file, detail) {
  violations.push({
    gate,
    file: path.relative(REPO_ROOT, file).replace(/\\/g, '/'),
    detail
  });
}

function walkJsFiles(dir, out = []) {
  if (!fs.existsSync(dir)) return out;
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) walkJsFiles(full, out);
    else if (entry.isFile() && entry.name.endsWith('.js')) out.push(full);
  }
  return out;
}

// 1. GATE-SUBPATH-INDEX-HTML
const indexHtmlPath = path.join(WWWROOT, 'index.html');
if (!fs.existsSync(indexHtmlPath)) {
  addViolation('GATE-SUBPATH-INDEX-HTML', indexHtmlPath, 'missing wwwroot/index.html');
} else {
  const html = fs.readFileSync(indexHtmlPath, 'utf8');
  const absAssetRegex = /\b(?:src|href)\s*=\s*["']\/(?!\/)(?:app\.js|styles\/|vendor\/|core\/|app\/|shared\/)[^"']*["']/g;
  for (const m of html.matchAll(absAssetRegex)) {
    addViolation('GATE-SUBPATH-INDEX-HTML', indexHtmlPath, `根绝对静态资源引用: ${m[0]}（应改为 ./ 相对路径）`);
  }
  for (const prefix of ['"/app/"', '"/core/"', '"/shared/"', '"/vendor/"']) {
    if (!html.includes(prefix)) {
      addViolation('GATE-SUBPATH-INDEX-HTML', indexHtmlPath, `importmap 缺少子路径前缀映射 ${prefix}`);
    }
  }
}

// 2. GATE-SUBPATH-API-HUB-SWAGGER
const networkCallRegex = /(?:axios\.(?:get|post|put|delete|patch|request)|(?:ragFetch|fetch)|\.withUrl)\s*\(\s*['"`]\/(?:api|hubs|swagger)\//g;
const jsFiles = [
  ...walkJsFiles(path.join(WWWROOT, 'app')),
  ...walkJsFiles(path.join(WWWROOT, 'core'))
];
for (const file of jsFiles) {
  const rel = path.relative(WWWROOT, file).replace(/\\/g, '/');
  if (rel === 'app/config/env.js') continue;
  const content = fs.readFileSync(file, 'utf8');
  for (const m of content.matchAll(networkCallRegex)) {
    addViolation('GATE-SUBPATH-API-HUB-SWAGGER', file, `硬编码根绝对网络请求: ${m[0]}（应改用 env.js 的 API_URL / HUB_URLS / APP_BASE_PATH）`);
  }
}

// 3. GATE-ROUTER-SUBPATH-BASE
const routerPath = path.join(WWWROOT, 'app', 'router', 'index.js');
if (fs.existsSync(routerPath)) {
  const routerCode = fs.readFileSync(routerPath, 'utf8');
  if (!/createWebHistory\s*\([^)]*APP_BASE_PATH[^)]*\)/.test(routerCode)) {
    addViolation('GATE-ROUTER-SUBPATH-BASE', routerPath, 'createWebHistory() 未传入 APP_BASE_PATH，子路径反代将导致路由白屏');
  }
}

// 4. GATE-DRAWER-RESPONSIVE-WIDTH
const componentsDir = path.join(WWWROOT, 'app', 'components');
for (const file of walkJsFiles(componentsDir)) {
  if (!path.basename(file).endsWith('Drawer.js')) continue;
  const content = fs.readFileSync(file, 'utf8');
  const fixedWidthRegex = /:?width\s*=\s*["']\s*\d+(?:px)?\s*["']/g;
  for (const m of content.matchAll(fixedWidthRegex)) {
    addViolation('GATE-DRAWER-RESPONSIVE-WIDTH', file, `抽屉使用固定像素宽度: ${m[0]}（应改为 width="min(..., 100vw)"）`);
  }
}

const report = {
  ok: violations.length === 0,
  checkedJsFiles: jsFiles.length,
  gates: [
    'GATE-SUBPATH-INDEX-HTML',
    'GATE-SUBPATH-API-HUB-SWAGGER',
    'GATE-ROUTER-SUBPATH-BASE',
    'GATE-DRAWER-RESPONSIVE-WIDTH'
  ],
  violationCount: violations.length,
  violations
};

console.log(JSON.stringify(report, null, 2));
if (!report.ok) process.exit(1);
