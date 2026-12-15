import {syncPresentation,isSectionData} from './sync-state.js?v=20261210-consistency3';
const dataTimes=new Map();let connected=false,lastSignalAt=0,events,callbacks={},lastOnline=navigator.onLine,probeRunning=false,recovering=false,started=false,recoveryNeeded=false;
const section=()=>{const hash=location.hash.slice(1);return !hash||hash==='main'?'home':hash;};
export function dataReceived(path,method='GET',requestSection=section()){
    connected=true;
    if(method==='GET'&&section()===requestSection&&isSectionData(path,requestSection))dataTimes.set(requestSection,Date.now());
    paint();
}
export function requestFailed(){connected=false;recoveryNeeded=true;paint();}
export function currentSection(){return section();}
function paint(){
    const el=document.getElementById('sync-status');if(!el)return;
    const p=syncPresentation({online:navigator.onLine,connected,lastDataAt:dataTimes.get(section()),lastSignalAt});
    if(el.dataset.state!==p.state)el.querySelector('[data-sync-announcement]').textContent=p.text;
    el.dataset.state=p.state;el.querySelector('[data-sync-text]').textContent=p.text;el.title=p.detail;
    el.querySelector('[data-sync-detail]').textContent=['offline','reconnecting','stale'].includes(p.state)?p.detail:'';
    const b=el.querySelector('button');b.hidden=p.state==='fresh'||!navigator.onLine;b.disabled=recovering;b.textContent=recovering?'Оновлюємо…':'Оновити';
}
async function recover(manual=false){
    if(recovering)return;
    // Background recovery preserves an open form and never repeats a mutation.
    if(!manual&&(document.querySelector('dialog[open]')||document.activeElement?.closest('form')||formHasDraft()||callbacks.canRecover?.()===false))return;
    recovering=true;paint();try{await callbacks.onRecover?.(manual);recoveryNeeded=false;}catch{connected=false;}finally{recovering=false;paint();}
}
export function startSync(options){
    callbacks=options;if(started)return;started=true;
    const el=document.getElementById('sync-status');el?.querySelector('button').addEventListener('click',()=>recover(true));
    events=new EventSource('/api/events');let opened=false;
    events.addEventListener('open',()=>{const restore=opened||recoveryNeeded;opened=true;connected=true;lastSignalAt=Date.now();paint();if(restore)recover();});
    events.addEventListener('change',()=>{const restore=!connected||recoveryNeeded;connected=true;lastSignalAt=Date.now();paint();if(restore)recover();callbacks.onChange?.();});
    events.addEventListener('error',()=>{connected=false;recoveryNeeded=true;paint();});
    window.addEventListener('offline',()=>{lastOnline=false;connected=false;recoveryNeeded=true;paint();});
    window.addEventListener('online',()=>{lastOnline=true;probe();});
    window.addEventListener('hashchange',paint);
    window.addEventListener('pagehide',()=>events.close(),{once:true});
    setInterval(()=>{paint();if(!lastOnline&&navigator.onLine){lastOnline=true;probe();}else if(!connected||Date.now()-lastSignalAt>45000)probe();},5000);
    paint();
}
async function probe(){
    if(!navigator.onLine||probeRunning)return;probeRunning=true;
    try{const r=await fetch('/api/health',{cache:'no-store',signal:AbortSignal.timeout(5000)});if(r.ok){const restore=!connected||recoveryNeeded;connected=true;paint();if(restore)await recover();}else{connected=false;paint();}}catch{connected=false;paint();}finally{probeRunning=false;}
}

export function formHasDraft(){
    return [...document.querySelectorAll('form input,form textarea,form select')].some(input=>
        !input.disabled&&!['hidden','submit','button','checkbox','radio'].includes(input.type)&&(input.tagName==='SELECT'?input.value!==(Array.from(input.options).find(o=>o.defaultSelected)||input.options[0])?.value:input.value!==input.defaultValue));
}
