const _subpathMatch = typeof window !== 'undefined'
    ? window.location.pathname.match(/^(\/plugins\/[^/]+)/)
    : null;
export const APP_BASE_PATH = _subpathMatch ? _subpathMatch[1] : '';
export const API_BASE_URL = APP_BASE_PATH;
export const API_BASE_PATH = `${APP_BASE_PATH}/api`;
export const HUB_BASE_PATH = `${APP_BASE_PATH}/hubs`;
export const API_URL = `${APP_BASE_PATH}/api`;
export const HUB_URLS = { index: `${APP_BASE_PATH}/hubs/index` };
