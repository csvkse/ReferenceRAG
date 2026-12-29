import {ipc,isDesktop} from './index.js';
import {HubConnectionBuilder} from '@microsoft/signalr';
import {HUB_URLS} from '/app/config/env.js';
export function createIndexConnection(hubUrl) {
  if(!isDesktop) {
    const getKey = () => localStorage.getItem('reference_rag_api_key') || '';
    return new HubConnectionBuilder()
      .withUrl(hubUrl || HUB_URLS.index, {
        withCredentials: true,
        headers: { 'X-API-Key': getKey() },
        accessTokenFactory: getKey
      })
      .withAutomaticReconnect()
      .build();
  }
  const handlers=new Map(); let remove;
  return {
    on(name,callback){handlers.set(name,callback);},
    onreconnected(){},
    async start(){remove=ipc.subscribe((name,payload)=>handlers.get(name)?.(payload));},
    async stop(){remove?.();handlers.clear();},
    async invoke(name){if(!['JoinIndexGroup','LeaveIndexGroup'].includes(name)) throw new Error('Unknown subscription');}
  };
}
