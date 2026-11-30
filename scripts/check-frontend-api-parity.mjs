/**
 * G-FE-1: Frontend/Backend API Parity & Orphan Endpoint Gate
 *
 * Ensures:
 *  1. Every method exported from Business/ReferenceRAG.Business/wwwroot/app/api/index.js
 *     is either referenced in non-test UI modules (wwwroot/app|core|shared) OR listed in
 *     ALLOWED_UNREFERENCED_API_METHODS with an explicit architectural reason.
 *  2. Every controller class in Host/ReferenceRAG.ApiHost/Controllers/*.cs has at least one
 *     registered route prefix mapped in app/api/index.js, direct UI fetch calls, or ALLOWED_BACKEND_ONLY_CONTROLLERS.
 *
 * Prevents adding backend features/endpoints or API wrappers that silently lack UI exposure.
 */
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __filename = fileURLToPath(import.meta.url);
const __dirname = path.dirname(__filename);
const REPO_ROOT = path.resolve(__dirname, '..');

const API_INDEX_PATH = path.join(REPO_ROOT, 'Business/ReferenceRAG.Business/wwwroot/app/api/index.js');
const WWWROOT_DIR = path.join(REPO_ROOT, 'Business/ReferenceRAG.Business/wwwroot');
const CONTROLLERS_DIR = path.join(REPO_ROOT, 'Host/ReferenceRAG.ApiHost/Controllers');

// Explicit allowlist of app/api/index.js methods that are intentionally CLI/external/legacy-alias only
const ALLOWED_UNREFERENCED_API_METHODS = new Set([
  // Superseded or batch/CLI helpers
  'sourcesApi.getByName',
  'sourcesApi.startIndex',
  'sourcesApi.getFiles',
  'sourcesApi.getFileLines',
  'sourcesApi.getFilesInfo',
  'indexJobsApi.startJob',
  'indexJobsApi.getAll',
  'indexApi.deleteAllModels',
  'indexApi.deleteAllData',
  'indexApi.rebuild',
  'indexApi.rebuildSource',
  'indexApi.rechunk',
  'indexApi.rechunkSource',
  'settingsApi.getCudaAvailability',
  'settingsApi.listComponentConfigs',
  'semanticTestApi.getPresets',
  'semanticTestApi.runPreset',
  'semanticTestApi.getStatistics',
  'modelsApi.getDownloadedRerankModels',
  'modelsApi.scanModels',
  'platformApi.getCapabilities',
  'platformApi.selectFolder', // Called via ragFetch('/api/platform/select-folder') in core/platform.js
  'openAiCompatApi.getModels', // External OpenAI SDK / ApiHelp quick preset
  'openAiCompatApi.getModel',
  'openAiCompatApi.embeddings',
  'openAiCompatApi.rerank',
  'openAiCompatApi.rerankSingle',
  'bm25IndexApi.indexDocument',
  'graphApi.node',
  'graphApi.subgraph',
  'chatApi.getConfig', // Managed via Settings.js loadChatConfig
  'chatApi.saveConfig',
  'fileSystemApi.getOutline', // Alias handled via fileSystemApi.getMetadata in Reader.js
  'logsApi.recordOperation', // Internal/CLI audit helper
  'knowledgeBasesApi.getById',
  'knowledgeBasesApi.getPaths',
  'knowledgeBasesApi.getFolderReconciliation', // Passed/managed in KnowledgeBases.js connector modal
  'knowledgeBasesApi.applyFolderReconciliation',
  'knowledgeBasesApi.listJobs'
]);

// Controller routes intentionally invoked by external clients, MCP, Auth middleware, or dedicated UI pages
const ALLOWED_BACKEND_ONLY_CONTROLLERS = new Set([
  'AuthController',        // Cookie/Key login/logout in Login.js & AuthStore
  'SetupController',       // First-run wizard / bootstrap
  'McpHttpController',     // MCP StreamableHTTP protocol endpoint (/api/mcp)
  'OpenAiCompatController' // External OpenAI/Cohere/Jina clients (/v1/*) & Chat benchmark
]);

function collectUiFiles(dir, results = []) {
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) {
      if (['vendor', 'tests', 'node_modules'].includes(entry.name)) continue;
      collectUiFiles(full, results);
    } else if ((entry.name.endsWith('.js') || entry.name.endsWith('.mjs')) && full !== API_INDEX_PATH) {
      results.push({ full, content: fs.readFileSync(full, 'utf8') });
    }
  }
  return results;
}

export function checkFrontendApiParity() {
  const apiSrc = fs.readFileSync(API_INDEX_PATH, 'utf8');
  const exportRegex = /export const (\w+) = \{([\s\S]*?)\n\};/g;
  const apiMethods = [];
  for (const match of apiSrc.matchAll(exportRegex)) {
    const apiName = match[1];
    const body = match[2];
    for (const prop of body.matchAll(/^\s{4}(\w+)\s*:/gm)) {
      apiMethods.push(`${apiName}.${prop[1]}`);
    }
  }

  const uiFiles = collectUiFiles(WWWROOT_DIR);
  const allUiContent = uiFiles.map(f => f.content).join('\n');

  const unreferencedNewMethods = [];
  for (const sym of apiMethods) {
    const usedInUi = uiFiles.some(f => f.content.includes(sym));
    if (!usedInUi && !ALLOWED_UNREFERENCED_API_METHODS.has(sym)) {
      unreferencedNewMethods.push(sym);
    }
  }

  const staleAllowlist = [...ALLOWED_UNREFERENCED_API_METHODS].filter(
    sym => apiMethods.includes(sym) && uiFiles.some(f => f.content.includes(sym))
  );

  // Check every controller has a mapped route or explicit server/protocol exemption
  const unmappedControllers = [];
  for (const fileName of fs.readdirSync(CONTROLLERS_DIR).filter(f => f.endsWith('Controller.cs'))) {
    const cls = path.basename(fileName, '.cs');
    if (ALLOWED_BACKEND_ONLY_CONTROLLERS.has(cls)) continue;
    const cs = fs.readFileSync(path.join(CONTROLLERS_DIR, fileName), 'utf8');
    const routeMatch = cs.match(/\[Route\("([^"]+)"\)\]/);
    if (!routeMatch) continue;
    let routePrefix = routeMatch[1].replace(/^~\//, '/').replace('[controller]', cls.replace(/Controller$/, '').toLowerCase());
    if (!routePrefix.startsWith('/')) routePrefix = '/' + routePrefix;
    const shortSegment = routePrefix.replace(/^\/api\//, '').split('/')[0].toLowerCase();

    const mappedInApiIndex = apiSrc.toLowerCase().includes(`/${shortSegment}`);
    const mappedInUi = allUiContent.toLowerCase().includes(`/${shortSegment}`);
    if (!mappedInApiIndex && !mappedInUi) {
      unmappedControllers.push(`${cls} (${routePrefix})`);
    }
  }

  return {
    totalApiMethods: apiMethods.length,
    unreferencedNewMethods,
    staleAllowlist,
    unmappedControllers
  };
}

if (process.argv[1] && path.resolve(process.argv[1]) === path.resolve(__filename)) {
  const result = checkFrontendApiParity();
  let failed = false;

  if (result.unreferencedNewMethods.length > 0) {
    failed = true;
    console.error('[G-FE-1 FAIL] api/index.js methods have zero UI references and are not in allowlist:');
    for (const s of result.unreferencedNewMethods) console.error('  -', s);
  }
  if (result.unmappedControllers.length > 0) {
    failed = true;
    console.error('[G-FE-1 FAIL] Backend controllers have no mapped frontend API/UI route:');
    for (const c of result.unmappedControllers) console.error('  -', c);
  }
  if (result.staleAllowlist.length > 0) {
    console.log('[G-FE-1 NOTE] These previously-unreferenced methods are now wired in UI (can trim allowlist):', result.staleAllowlist.join(', '));
  }

  if (failed) process.exit(1);
  console.log(`[G-FE-1 PASS] Verified ${result.totalApiMethods} frontend API methods and controller parity.`);
}
