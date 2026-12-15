import {dataReceived,requestFailed,currentSection} from './sync.js?v=20261210-consistency3';
let csrf = '';
export async function initCsrf() {
    const response = await fetch('/api/csrf', { credentials: 'same-origin' });
    csrf = (await response.json()).token;
}
export async function api(path, body) {
    const requestSection=currentSection();let response;
    try { response = await fetch('/api' + path, {
        method: body === undefined ? 'GET' : 'POST',
        credentials: 'same-origin',
        signal: AbortSignal.timeout(body===undefined?15000:30000),
        headers: body === undefined ? {} : { 'Content-Type': 'application/json', 'X-CSRF': csrf },
        ...(body === undefined ? {} : { body: JSON.stringify(body) })
    }); } catch { requestFailed();throw new Error(body===undefined?'Сервер недоступний. Показані дані можуть бути застарілими.':'Зв’язок перервався. Перевірте результат дії в історії перед повторною спробою.'); }
    dataReceived(response.ok?path:'',body===undefined?'GET':'POST',requestSection);
    let data;
    try { data = await response.json(); } catch { data = {}; }
    if (!response.ok) throw new Error(data.error || (response.status === 401 ? 'Увійдіть у свій обліковий запис.' : response.status === 403 ? 'Недостатньо прав для цієї дії.' : response.status === 429 ? 'Забагато спроб. Зачекайте хвилину.' : 'Не вдалося виконати дію.'));
    return data;
}
export function esc(value) {
    return String(value ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
}
export const money = value => new Intl.NumberFormat('uk-UA', { maximumFractionDigits: 2 }).format(Number(value || 0));
export const date = value => value ? new Intl.DateTimeFormat('uk-UA', { timeZone: 'Europe/Kyiv', dateStyle: 'short', timeStyle: 'short' }).format(new Date(value)) : '—';
