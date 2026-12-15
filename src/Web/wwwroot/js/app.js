import {bindAccess,readinessMarkup} from './access.js?v=20261210-consistency3';
import {personNameMarkup} from './person-name.js?v=20261210-consistency3';
import {bindHardening,sharingMarkup,identityActivity} from './hardening.js?v=20261210-consistency3';
import {startSync,dataReceived,formHasDraft} from './sync.js?v=20261210-consistency3';
import {bindCompletion,ticketMarkup,openReset,supportHasDraft,refreshTicketPanel} from './completion.js?v=20261210-consistency3';
import {renderFinance,replacementMarkup,financeBadge} from './finance.js?v=20261210-consistency3';
import { api, initCsrf, esc, money, date } from './api.js?v=20261210-consistency3';
import { showMap } from './map.js?v=20261210-consistency3';
import { renderManagement, refreshManagement } from './management.js?v=20261210-consistency3';
import { openZone as showZone } from './zone.js?v=20261210-consistency3';
import { renderMemberships } from './memberships.js?v=20261210-consistency3';
import { bindJourneyTools, supportMarkup } from './journey-tools.js?v=20261210-consistency3';

const $ = id => document.getElementById(id);
const openDemoPanels=new Set();
document.addEventListener('toggle',event=>{
    const panel=event.target;
    if(!panel.matches?.('details[data-demo-key]')||!panel.isConnected)return;
    if(panel.open)openDemoPanels.add(panel.dataset.demoKey);else openDemoPanels.delete(panel.dataset.demoKey);
},true);
let rememberedCity = 1;
try { rememberedCity = Number(localStorage.getItem('rush-city')) || 1; } catch {}
const state = {
    user: null, demo: false, cities: [], cityId: rememberedCity, zones: [], activity: null,
    zone: null, spot: null, profile: null, q: '', type: '', rate: '', near: null,
    onlyFree: false, favorites: false, covered: false, sort: 'free', offset: 0
};
const labels = {
    Free: 'Вільне', Reserved: 'Резерв', Leased: 'Абонемент', Occupied: 'Зайняте',
    Blocked: 'Заблоковане', Unknown: 'Стан не підтверджено', Active: 'Діє', Upcoming: 'Ще не почався',
    Fulfilled: 'Виконано', Cancelled: 'Скасовано', Expired: 'Завершено', Paid: 'Оплачено', Unpaid: 'До сплати',Refunded:'Повернено',Waived:'Нарахування скасовано',Review:'Очікує перевірки'
};
const button = (text, action, id = '', style = '') =>
    '<button type="button" class="btn ' + style + '" data-action="' + action + '" data-id="' + esc(id) + '">' + esc(text) + '</button>';
const badge = status => '<span class="status ' + esc(status) + '">' + esc(labels[status] || status) + '</span>';
const empty = (title, text, action = '') =>
    '<div class="empty"><h3>' + esc(title) + '</h3><p>' + esc(text) + '</p>' + action + '</div>';
const heading = (title, text) => '<div class="page-heading"><h1>' + esc(title) + '</h1><p>' + esc(text) + '</p></div>';
const close = id => '<button type="button" class="icon-btn" data-action="close" data-id="' + id + '" aria-label="Закрити">×</button>';
const isStaff = () => state.user?.roles.some(role => ['Operator', 'Administrator'].includes(role));
const city = () => state.cities.find(c => c.id === state.cityId) || state.cities[0];
const mapLink = (lat, lng) => 'https://www.google.com/maps/dir/?api=1&destination=' + encodeURIComponent(lat + ',' + lng) + '&travelmode=driving';
const calendarDate = value => {
    const day = String(value).slice(0, 10);
    return new Intl.DateTimeFormat('uk-UA', { dateStyle: 'short', timeZone: 'Europe/Kyiv' }).format(new Date(day + 'T12:00:00Z'));
};
function today() {
    const parts = new Intl.DateTimeFormat('en-CA', { timeZone: 'Europe/Kyiv', year: 'numeric', month: '2-digit', day: '2-digit' }).formatToParts(new Date());
    const part = type => parts.find(p => p.type === type).value;
    return part('year') + '-' + part('month') + '-' + part('day');
}
function context() {
    return { state, api, esc, money, date, button, badge, heading, empty, close, labels,
        toast, ask, confirm: confirmAction, route, openAuth, openZone, homeData, activity,
        activeMarkup, timers, today, calendarDate, mapLink, replacementMarkup:()=>replacementMarkup(context()) };
}
let toastTimer;
function toast(text, error = false) {
    $('toast').textContent = text;
    $('toast').className = 'toast visible' + (error ? ' error' : '');
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => $('toast').classList.remove('visible'), 5000);
}
function header() {
    const current = location.hash.slice(1) || 'home';
    const links = [['home', 'Знайти місце'], ['trips', 'Мої поїздки'], ['leases', 'Абонементи'], ['help', 'Допомога'], ...(state.user?[['support','Підтримка']]:[])];
    if(state.user)links.push(['wallet','Баланс']);
    if (isStaff()) links.push(['operator','Оператор'],['service','Сервіс'],['reports','Звіти']);
    if (state.user?.roles.includes('Administrator')) links.push(['settings', 'Керування']);
    $('header').classList.toggle('staff', !!isStaff());
    $('header').innerHTML = '<a class="wordmark" href="#home" aria-label="RUSH (руш) — головна">' +
        '<img class="brand-logo" src="/assets/logo.svg" alt="RUSH" width="136" height="34"></a>' +
        '<nav class="site-nav" aria-label="Головне меню">' + links.map(([url, text]) =>
            '<a href="#' + url + '" class="' + (current === url ? 'active' : '') + '">' + text + '</a>').join('') +
        '</nav><div class="header-actions"><select id="city-select" class="city-select" aria-label="Місто">' +
        state.cities.map(c => '<option value="' + c.id + '" ' + (c.id === state.cityId ? 'selected' : '') + '>' + esc(c.name) + '</option>').join('') +
        '</select>' + (state.user ? '<a class="notification-link" href="#notifications" aria-label="Сповіщення">◉ <span id="notification-count">0</span></a><a class="btn light" href="#profile">' + esc(state.user.name.split(' ')[0]) + '</a>' : button('Увійти', 'auth')) + '</div>';
}
async function session() {
    const me = await api('/me');
    state.user = me.user; state.demo = me.demo;
    await initCsrf(); header();
}
async function activity() {
    state.activity = state.user ? await api('/activity') : null;
    if (state.activity) state.offset = new Date(state.activity.serverTime) - Date.now();
    return state.activity;
}
async function openZone(id, options = {}) { await showZone(context(), id, options); }

function activeMarkup() {
    const activity = state.activity;
    if (activity?.booking && !activity?.session) {
        const b = activity.booking;const entryProcessing=b.arrivalConfirmedAt&&(b.rawOccupied||b.stableOccupied);const upcoming=new Date(b.scheduledAt)>new Date(Date.now()+state.offset);
        return `<section class="activity"><div><span class="eyebrow">${upcoming?'Заплановане прибуття':'Місце чекає на тебе'}</span>
            <h3>${esc(b.zoneName + ' · ' + b.spotNumber)}</h3><p>${esc(b.cityName + (b.plate?' · '+b.plate:''))}</p>
            <p class="small">Прибуття ${date(b.scheduledAt)} — ${date(b.expiresAt)} · неявка: ${money(b.noShowFee)} ₴</p><p class="small">Завершення: ${b.endsAt?date(b.endsAt):'до фактичного виїзду'}. ${b.endsAt?'Перевищення — тариф ×4 за початі хвилини.':'Стандартний похвилинний тариф.'}</p><p>Код бронювання <strong>${esc(b.reference)}</strong></p><div class="activity-actions">
            ${b.precheckResult&&b.precheckResult!=='Available'?'<p class="review-note">'+esc(b.precheckReason)+'</p>':''}
            ${upcoming?button('Змінити авто','journey-change-car',b.id,'outline'):b.arrivalConfirmedAt ? '<span class="tag">Блокіратор відкрито'+(activity.accessCommand?.bookingId===b.id&&activity.accessCommand?.validUntil?' · заїзд до '+date(activity.accessCommand.validUntil):' · очікуйте стан дозволу')+'</span>' : (activity.accessCommand?.bookingId===b.id&&activity.accessCommand?.status==='Pending'?'<span class="tag">Блокіратор відкривається…</span>':button('Відкрити місце', 'access-open', b.id)) +
                (activity.accessCommand?.bookingId===b.id&&activity.accessCommand?.status==='Pending'?'':button('Змінити авто', 'journey-change-car', b.id, 'outline'))}
            ${upcoming?button('Перенести','completion-reschedule',b.id,'outline'):''}
            ${entryProcessing?'<span class="tag">Заїзд обробляється</span> '+button('Це чуже авто','hardening-review-booking',b.id,'outline'):button('Скасувати','cancel',b.id,'outline')}
            ${button('Є проблема', 'journey-report', b.spotId, 'outline')}</div>
            ${state.demo && !upcoming ? '<details class="demo-controls" data-demo-key="booking-'+b.id+'" '+(openDemoPanels.has('booking-'+b.id)?'open':'')+'><summary>Симулятор заїзду</summary><p>Перед сигналом дочекайтеся підтвердження відкриття блокіратора. Датчик стабілізує стан за 5 секунд.</p>' +
                (b.arrivalConfirmedAt ? button('Авто заїхало', 'demo-enter', '', 'compact') : (b.hasEntryCamera?button('Емулювати читання номера','access-camera',b.id,'compact'):'')) + '</details>' : ''}
            </div><div class="timer-block"><div class="timer" data-expires="${esc(b.expiresAt)}">—</div>
            <div class="timer-label">${upcoming?'до завершення вікна прибуття':'залишилося на доїзд'}</div></div></section>`;
    }
    if (activity?.session) {
        const s = activity.session;
        return `<section class="activity"><div><span class="eyebrow">${s.plannedEndAt&&new Date(s.plannedEndAt)<new Date(Date.now()+state.offset)?'Перевищення часу · тариф ×4':'Стоянка триває'}</span>
            <h3>${esc(s.zoneName + ' · ' + s.spotNumber)}</h3><p>${esc(s.plate||'Доступ вашого профілю')} · ${s.leaseId ? 'за абонементом' : money(s.hourlyRate) + ' ₴/год'}</p>
            <p class="small">${s.leaseId ? 'Покриття до ' + date(s.coverageEnd) + '. Після цього — ' + money(s.hourlyRate*(s.billingVersion>=1?4:1)) + ' ₴/год, похвилинно.' : (s.plannedEndAt?'Звільніть місце до '+date(s.plannedEndAt)+'. Після цього — '+money(s.hourlyRate*4)+' ₴/год, похвилинно.':'До фактичного виїзду · стандартна похвилинна оплата.')}</p>
            ${s.needsReview?'<p class="review-note">Через перерву зв’язку остаточний розрахунок перевірить оператор.</p>':''}
            ${s.identityState==='Disputed'?'<p class="review-note">Прив’язка авто на перевірці. Подальші списання призупинено.</p>':''}
            ${s.identityState==='Pending'?button('Підтвердити свою стоянку','hardening-consent',s.id,'outline'):button('Це не моя стоянка','hardening-review-session',s.id,'outline')}
            ${s.plannedEndAt&&!s.leaseId&&new Date(s.plannedEndAt)>new Date(Date.now()+state.offset)?button('Продовжити стоянку','access-extend',s.id,'outline'):''}
            ${button('Є проблема', 'journey-report', s.spotId, 'outline')}
            ${state.demo ? '<details class="demo-controls" data-demo-key="session-'+s.id+'" '+(openDemoPanels.has('session-'+s.id)?'open':'')+'><summary>Симулятор виїзду</summary>' + button('Авто виїхало', 'demo-exit', '', 'compact') + '</details>' : ''}
            </div><div class="timer-block"><div class="timer" data-entry="${esc(s.entryAt)}" data-rate="${s.hourlyRate}" data-planned-end="${esc(s.plannedEndAt||'')}" data-billing-version="${s.billingVersion||0}"
            ${s.leaseId ? 'data-covered-until="' + esc(s.coverageEnd) + '"' : ''}>—</div>
            <div class="timer-label">${s.leaseId ? 'доплата понад абонемент' : 'орієнтовна сума · за початі хвилини'}</div></div></section>`;
    }
    if (activity?.debt > 0) return '<section class="debt-note"><div><strong>Є неоплачена стоянка: ' + money(activity.debt) +
        ' ₴</strong><p>Сплатіть її перед новим бронюванням або купівлею абонемента.</p></div><a class="btn" href="#wallet">До оплати</a></section>';
    return '';
}

function cards(zones) {
    if (!zones.length) return empty('Поки немає збігів', state.favorites ?
        'У цьому місті немає обраних парковок за цими фільтрами.' : 'Змініть пошук або фільтри.', button('Скинути фільтри', 'reset', '', 'light'));
    return zones.map(z => `<article class="parking-card">
        <div class="card-top"><span class="tag ${z.freeSpots ? 'lime' : 'gray'}">${z.freeSpots} із ${z.totalSpots} вільних</span>
        <button type="button" class="favorite-btn ${z.isFavorite ? 'selected' : ''}" data-action="journey-favorite" data-id="${z.id}"
        aria-label="${esc((z.isFavorite ? 'Прибрати з обраного: ' : 'Зберегти: ') + z.name)}" aria-pressed="${z.isFavorite}">${z.isFavorite ? '♥' : '♡'}</button></div>
        <button type="button" class="card-open" data-action="zone" data-id="${z.id}">
        <div class="card-facts">${z.isCovered ? 'Крита' : 'Відкрита'}${z.distanceKm != null ? ' · ' + Number(z.distanceKm).toFixed(1) + ' км' : ''}
        ${z.chargingSpots ? ' · зарядка' : ''}</div><h3>${esc(z.name)}</h3><p>${esc(z.address)}</p>
        ${z.maintenanceEndsAt?'<span class="maintenance-note" title="'+esc(z.maintenanceReason)+'">⚒ '+(new Date(z.maintenanceStartsAt)>new Date()?'Роботи з '+date(z.maintenanceStartsAt):'Роботи до '+date(z.maintenanceEndsAt))+'</span>':''}
        ${z.monthlyRate != null ? '<span class="monthly-hint">' + money(z.monthlyRate) + ' ₴/місяць · своє місце</span>' : ''}
        <div class="card-bottom"><span class="price">${money(z.hourlyRate)} <small>₴/год</small></span>
        <span class="detail">${z.freeSpots ? 'Обрати місце' : 'Переглянути'}</span></div></button></article>`).join('');
}
let homeVersion = 0;
async function homeData() {
    const version = ++homeVersion;
    const parameters = new URLSearchParams({ cityId: state.cityId, sort: state.sort });
    if (state.q) parameters.set('q', state.q);
    if (state.type) parameters.set('type', state.type);
    if (state.rate) parameters.set('maxRate', state.rate);
    if (state.onlyFree) parameters.set('onlyFree', 'true');
    if (state.covered) parameters.set('covered', 'true');
    if (state.favorites) parameters.set('favorites', 'true');
    if (state.near) { parameters.set('lat', state.near.lat); parameters.set('lng', state.near.lng); parameters.set('radius', '20'); }
    const zones = await api('/zones?' + parameters);
    await activity();
    if (version !== homeVersion || !$('parking-list')) return;
    state.zones = zones;
    $('parking-list').innerHTML = cards(zones);
    $('parking-count').textContent = zones.length + ' локацій · ' + city().name;
    $('map-free').textContent = zones.reduce((sum, z) => sum + z.freeSpots, 0) + ' вільних місць';
    const detailsOpen = $('activity').querySelector('details')?.open;
    $('activity').innerHTML = activeMarkup();
    if (detailsOpen && $('activity').querySelector('details')) $('activity').querySelector('details').open = true;
    showMap(zones, openZone, city());
    timers();
}
async function home() {
    const c = city();
    $('main').innerHTML = `<section class="hero"><div class="hero-copy">
        <div class="eyebrow">Паркування · ${esc(c.name)}</div><h1>Знайди місце.<br><em>Продовжуй день.</em></h1>
        <p>Вільні місця на поїздку або своє місце на місяць.</p>
        <form id="search-form" class="search-form"><label class="sr-only" for="search">Адреса або назва парковки</label>
        <div class="search-field"><input id="search" name="q" maxlength="100" placeholder="Куди їдеш?" value="${esc(state.q)}">
        <button type="submit" aria-label="Знайти парковку">⌕</button></div>
        <div class="search-options"><select name="type" aria-label="Тип місця"><option value="">Усі місця</option>
        <option value="Charging">Із зарядкою</option><option value="Accessible">Доступні місця</option></select>
        <select name="rate" aria-label="Ціна"><option value="">Будь-яка ціна</option><option value="20">До 20 ₴/год</option>
        <option value="35">До 35 ₴/год</option><option value="50">До 50 ₴/год</option></select>
        <button class="geo" type="button" data-action="geo" aria-label="Парковки біля мене">⌖</button></div></form></div>
        <div class="map-shell"><div id="parking-map" class="map" aria-label="Карта парковок"></div><div class="map-top">
        <span class="map-label">${esc(c.name)}, Україна</span><span class="map-label" id="map-free">Завантаження…</span></div></div></section>
        <div id="activity"></div><div class="section-top"><h2>Парковки поруч із планами</h2><p id="parking-count"></p></div>
        <div class="parking-toolbar"><label>Показувати першими<select id="sort" aria-label="Сортування">
        <option value="free">Більше вільних місць</option><option value="price">Дешевші</option><option value="distance">Ближчі до мене</option></select></label>
        <label class="check-field"><input id="filter-free" type="checkbox" ${state.onlyFree ? 'checked' : ''}>Є вільні</label>
        <label class="check-field"><input id="filter-covered" type="checkbox" ${state.covered ? 'checked' : ''}>Криті</label>
        <label class="check-field"><input id="filter-favorites" type="checkbox" ${state.favorites ? 'checked' : ''}>Обране</label></div>
        <section id="parking-list" class="parking-grid" aria-label="Парковки"></section>
        <section class="how-strip"><div><h3>На одну поїздку</h3><p>Зараз або на обрану дату. Вікно прибуття — 15 хвилин; умови неявки відомі до підтвердження.</p></div>
        <div><h3>На щодень</h3><p>Конкретне місце на календарний місяць. Умови й сума відомі до покупки.</p></div>
        <div><h3>Зі зміною планів</h3><p>Скасування, повернення й звернення до оператора доступні у профілі та поїздках.</p></div></section>`;
    $('search-form').elements.type.value = state.type;
    $('search-form').elements.rate.value = state.rate;
    $('sort').value = state.sort;
    await homeData();
}

let tripsRequest=0;
async function trips() {
    const request=++tripsRequest,hash=location.hash;
    if(hash!=='#trips')return;
    if (!state.user) {
        $('main').innerHTML = heading('Твої поїздки', 'Бронювання та квитанції в одному місці.') +
            empty('Увійди, щоб побачити поїздки', 'Історія доступна лише власнику облікового запису.', button('Увійти', 'auth'));
        return;
    }
    const a = await activity();
    const markup = heading('Твої поїздки', 'Поточна стоянка, бронювання та історія оплат.') +
        '<div id="activity">' + activeMarkup() + '</div>'+identityActivity(context(),a)+await replacementMarkup(context())+'<section class="panel"><h2>Історія стоянок</h2>' +
        (!a.history.length ? empty('Поки без стоянок', 'Після першого виїзду тут з’явиться квитанція.') :
        '<div class="table-wrap"><table><thead><tr><th>Парковка</th><th>Заїзд</th><th>Час</th><th>Сума</th><th>Оплата</th><th></th></tr></thead><tbody>' +
        a.history.map(s => '<tr><td><strong>' + esc(s.zoneName) + '</strong><br>' + esc(s.cityName + (s.plate?' · '+s.plate:'') + ' · ' + s.spotNumber) +
            '</td><td class="nowrap">' + date(s.entryAt) + '</td><td>' + Math.max(1, Math.ceil((new Date(s.exitAt) - new Date(s.entryAt)) / 60000)) +
            ' хв' + (s.leaseId ? '<br><span class="small muted">' + s.billableMinutes + ' платних</span>' : '') +
            '</td><td>' + money(s.totalCost) + ' ₴</td><td>' + (s.leaseId && !s.totalCost ? '<span class="tag lime">Абонемент</span>' : badge(s.paymentStatus)) +
            '</td><td>' + (s.needsReview||s.paymentStatus==='Review'?'<span class="small muted">Очікує перевірки</span>':s.paymentStatus === 'Unpaid' ? button('Сплатити', 'pay', s.sessionId, 'compact lime') :
                button('Квитанція', 'receipt', s.sessionId, 'compact light'))+(s.billingWaived?'':' '+button('Перевірити прив’язку','hardening-review-session',s.sessionId,'compact light')) + '</td></tr>').join('') + '</tbody></table></div>') +
        '</section><section class="panel"><h2>Бронювання</h2>' +
        (!a.bookings.length ? '<p class="muted">Тут зберігатиметься історія резервувань.</p>' :
        '<div class="table-wrap"><table><thead><tr><th>Парковка</th><th>Код</th><th>Прибуття</th><th>Стан</th><th></th></tr></thead><tbody>' +
        a.bookings.map(b => '<tr><td>' + esc(b.zoneName + ' · ' + b.spotNumber) + '</td><td>' + esc(b.reference) +
            '</td><td>' + date(b.scheduledAt) + '<br><span class="small muted">'+(b.endsAt?'до '+date(b.endsAt):b.isOpenEnded?'до виїзду':'попередні умови')+'</span></td><td>' + badge(b.status) +
            (b.cancelReason ? '<br><span class="small muted">' + esc(b.cancelReason) + '</span>' : '') +
            '</td><td>' + (b.status !== 'Active' ? button('Забронювати знову','zone',b.zoneId,'compact light'):button('Скасувати','cancel',b.id,'compact light')+(state.activity?.booking?.id===b.id&&(state.activity.booking.arrivalConfirmedAt||(state.activity.accessCommand?.bookingId===b.id&&state.activity.accessCommand?.status==='Pending'))?'':' '+button('Змінити авто','journey-change-car',b.id,'compact light'))+(new Date(b.scheduledAt)>new Date()? ' '+button('Перенести','completion-reschedule',b.id,'compact light'):'')) +
            (b.changeCount?' '+button('Історія змін','access-history',b.id,'compact light'):'')+'</td></tr>').join('') + '</tbody></table></div>') + '</section>';
    if(request!==tripsRequest||hash!==location.hash)return;
    $('main').innerHTML=markup;
    timers();
}
async function profile() {
    if (!state.user) { location.hash = 'home'; openAuth(); return; }
    state.profile = await api('/profile');
    $('main').innerHTML = heading('Твій профіль', state.user.name) +
        await readinessMarkup(context(),false)+'<div class="two-columns"><section class="panel"><h2>Автомобілі</h2>' +
        state.profile.vehicles.map(v => '<div class="summary-line vehicle-line"><div><strong>' + esc(v.plate) + '</strong><br><span class="small muted">' +
            esc(v.label) + '</span></div>' + (v.id===state.profile.account.defaultVehicleId?'<span class="tag lime">Обране авто</span>':button('Обрати','finance-default',v.id,'compact lime'))+' '+button('Прибрати','journey-archive-car',v.id,'compact light')+(v.accessRole==='Owner'?' '+button('Поділитися','hardening-share',v.id,'compact light'):'<span class="tag">Спільне авто</span>') + '</div>').join('') +
        '<form id="vehicle-form"><label>Державний номер<input name="plate" placeholder="AA 1234 BC" minlength="3" maxlength="20" required></label>' +
        '<label>Позначка для себе · необов’язково<input name="label" placeholder="Наприклад, сімейне авто" maxlength="80"></label>' +
        '<button class="btn lime" type="submit">Додати автомобіль</button></form></section><section class="panel"><h2>Обліковий запис</h2><p>' +
        esc(state.user.email) + '</p><p class="muted">Поїздки, абонементи й звернення прив’язані до цього профілю.</p>' +
        button('Змінити пароль','completion-password','','light')+' '+button('Вийти', 'logout', '', 'outline') + '</section></div>'+personNameMarkup(state.profile.account,context())+'<div id="profile-sharing">'+await sharingMarkup(context())+'</div><div id="profile-support">' + await ticketMarkup(context())+await supportMarkup(context()) + '</div>';
}
function help() {
    const items = [
        ['Чуже авто або помилкова стоянка?', 'У поїздках оберіть перевірку прив’язки. Під час обробки заїзду звичайне скасування призупинено. Оператор перевірить дані, а проведені кошти за потреби поверне адміністратор. Нова прив’язка до іншого водія потребує його підтвердження.'],
        ['Спільний автомобіль?', 'Власник доступу надсилає запрошення на пошту зареєстрованого користувача. Після прийняття у профілі з’явиться той самий автомобіль. Баланси й історії поїздок залишаються особистими.'],
        ['Що при простої сервера?', 'Періоди недоступності зберігаються в БД. Якщо простій перетнув вікно прибуття, автоматичного штрафу за неявку немає.'],
        ['Як оскаржити штраф?', 'У балансі біля нарахування натисніть «Оскаржити / листування». Підтримка перевірить обставини, адміністратор погодить повернення з причиною. Повернеться сплачена сума, несплачений залишок анулюється.'],
        ['Як забронювати?', 'Оберіть місто, парковку й місце. Для парковки з в’їзною камерою вкажіть автомобіль із профілю. Можна обрати зараз або дату до 30 днів наперед. Вікно прибуття — 15 хвилин; неявка без скасування коштує одну годину погодженого тарифу.'],
        ['Плани змінилися?', 'До початку вікна прибуття бронь можна перенести на іншу дату: спочатку покажемо тариф і зміну гарантійного резерву. Якщо перенесення неможливе, попередня бронь збережеться. До завершення вікна можна скасувати бронь без штрафу. Авто можна змінити до запиту відкриття блокіратора.'],
        ['Що після прибуття?', 'Безпечно зупиніться в заїзній кишені та відкрийте своє місце. Дочекайтеся відповіді блокіратора. Датчик підтвердить заїзд; дозвіл належить вашому акаунту.'],
        ['Як рахується вартість?', 'Кожна почата хвилина рахується один раз від моменту заїзду. Звичайна хвилина, що вже почалася, зберігає свою ціну; наступні хвилини після погодженого завершення — ×4. Після обраного завершення ставка зростає вчетверо; у режимі «До виїзду» діє стандартна ставка. Абонемент покриває стоянку у свій строк, після нього — ставка ×4. Перед бронюванням резервується вартість чотирьох годин, після виїзду фактична сума списується з балансу. Непокритий залишок стає боргом.'],
        ['Що дає абонемент?', 'Конкретне місце вашого профілю на календарний місяць. Авто можна вибирати перед кожним заїздом. Заїзди в межах строку покриваються ним. Після завершення абонемента діє похвилинна оплата за ставкою ×4.'],
        ['Як скасувати абонемент?', 'До початку — повне повернення. Після початку — за невикористані повні дні. У перші 10 хвилин без заїздів теж повертається вся сума. Дія припиняється відразу.'],
        ['Що робити, якщо місце зайняте?', 'Надішліть проблему з чинної броні або абонемента. Система запропонує доступні альтернативи з погодженням ціни; оператор також побачить звернення у пульті. Платіж за чужий заїзд водію не нараховується.'],
        ['Як працює обране?', 'Сердечко зберігає парковку у вашому профілі. Увімкніть фільтр «Обране», щоб швидко знайти свої локації у вибраному місті.'],
        ['Як показати датчик?', 'У чинній броні або абонементі натисніть відкриття блокіратора, дочекайтеся підтвердження контролера й увімкніть симулятор заїзду. Для виїзду є окремий симулятор. Потрібно 5 секунд стабільного сигналу.'],
        ['Це справжні парковки й платежі?', 'Київ і Львів показані на карті, але локації, тарифи, доступність і фінансові операції навчальні. Реальні гроші не списуються.']
    ];
    $('main').innerHTML = heading('Перед першою поїздкою', 'Від пошуку місця до скасування й повернення.') +
        '<div class="help-grid">' + items.map(([h, p]) => '<section class="panel"><h3>' + h + '</h3><p>' + p + '</p></section>').join('') + '</div>';
}
function openAuth(register = false) {
    $('auth-dialog').innerHTML = '<div class="dialog-head"><div><span class="eyebrow">RUSH · руш у своїх справах</span><h2>' +
        (register ? 'Створити профіль' : 'З поверненням') + '</h2><p>' +
        (register ? 'Зберігайте авто, бронювання та абонементи.' : 'Увійдіть, щоб обрати своє місце.') + '</p></div>' + close('auth-dialog') +
        '</div><form id="auth-form" data-register="' + register + '">' +
        (register ? '<label>Ім’я<input name="firstName" autocomplete="given-name" maxlength="80" required></label><label>Прізвище<input name="lastName" autocomplete="family-name" maxlength="80" required></label><label>По батькові · необов’язково<input name="patronymic" autocomplete="additional-name" maxlength="80"></label>' : '') +
        '<label>Електронна пошта<input name="email" type="email" autocomplete="username" maxlength="254" required></label>' +
        '<label>Пароль<input name="password" type="password" autocomplete="' + (register ? 'new-password' : 'current-password') +
        '" minlength="' + (register ? 8 : 1) + '" maxlength="128" required></label>' +
        (register ? '<p class="small muted">Від 8 символів, щонайменше одна літера й одна цифра.</p>' : '') +
        '<div id="auth-error" class="form-error" role="alert"></div><button class="btn lime" type="submit">' +
        (register ? 'Створити профіль' : 'Увійти') + '</button></form><div class="auth-switch">' +
        (register ? 'Уже маєте профіль? ' : 'Уперше тут? ') + '<button class="text-btn" data-action="' +
        (register ? 'auth' : 'register') + '">' + (register ? 'Увійти' : 'Зареєструватись') + '</button></div>'+(!register?'<p><button type="button" class="text-btn" data-action="completion-forgot">Забули пароль?</button></p>':'');
    if (!$('auth-dialog').open) $('auth-dialog').showModal();
}
function receipt(id) {
    const r = state.activity.history.find(s => s.sessionId === id);
    if (!r) return;
    const line = (key, value) => '<div class="summary-line"><span>' + key + '</span><span>' + esc(value) + '</span></div>';
    $('receipt-dialog').innerHTML = '<div class="dialog-head"><div><span class="eyebrow">Електронна квитанція</span><h2>Стоянку завершено</h2></div>' +
        close('receipt-dialog') + '</div><article class="receipt"><p class="small muted">Навчальний документ. Оплата демонстраційна.</p>' +
        line('Парковка', r.cityName + ' · ' + r.zoneName) + line('Адреса', r.address) + line('Місце / автомобіль', r.spotNumber + (r.plate?' / '+r.plate:'')) +
        line('Заїзд', date(r.entryAt)) + line('Виїзд', date(r.exitAt)) + line('Тариф', money(r.hourlyRate) + ' ₴/год') +
        (r.leaseId ? line('Абонемент', '№' + r.leaseId) + line('Покритий час', Math.ceil(r.coveredSeconds / 60) + ' хв') : '') +
        (r.plannedEndAt?line('Погоджене завершення',date(r.plannedEndAt)):'')+line('Платні хвилини', r.billableMinutes)+(r.billingVersion>=1?line('Звичайний тариф',r.regularMinutes+' хв · '+money(r.regularCost)+' ₴')+line('Перевищення ×4',r.overtimeMinutes+' хв · '+money(r.overtimeCost)+' ₴'):'') + line('Квитанція', r.receiptReference || 'Не сформовано')+(r.billingWaived?line('Рішення','Початкове нарахування скасовано')+line('Повернено',money(r.refundedAmount)+' ₴'):'') +
        '<div class="summary-line"><strong>Разом</strong><strong class="total">' + money(r.totalCost) + ' ₴</strong></div></article>' +
        button('Друкувати / зберегти PDF', 'print', '', 'light');
    $('receipt-dialog').showModal();
}
async function route() {
    header(); bindJourneyTools(context());
bindAccess(context());bindCompletion(context());bindHardening(context());await financeBadge(context());
    try {
        const current = location.hash.slice(1) || 'home';
        if(current.startsWith('reset=')){openReset(decodeURIComponent(current.slice(6)));await home();}
        else if(current==='support'){if(!state.user){openAuth();return;}$('main').innerHTML=heading('Підтримка','Листування та розгляд спірних ситуацій.')+await ticketMarkup(context(),isStaff());}
        else if (current === 'home') await home();
        else if (current === 'trips') await trips();
        else if (current === 'leases') await renderMemberships(context());
        else if (current === 'profile') await profile();
        else if(['wallet','notifications','service'].includes(current))await renderFinance(current,context());
        else if (['operator', 'reports', 'settings'].includes(current)) {
            if (!isStaff()) throw new Error('Розділ доступний оператору та адміністратору.');
            if (current === 'settings' && !state.user.roles.includes('Administrator')) throw new Error('Керування доступне адміністратору.');
            await renderManagement(current, context());
        } else {help();dataReceived('/__static__');}
    } catch (error) { $('main').innerHTML = empty('Не вдалося завантажити розділ', error.message, button('Спробувати ще', 'reload', '', 'light')); }
}
function ask(title, label, initial = '') {
    return new Promise(resolve => {
        const dialog = $('confirm-dialog');
        dialog.innerHTML = '<div class="dialog-head"><h2>' + esc(title) + '</h2>' + close('confirm-dialog') +
            '</div><form id="confirm-form"><label>' + esc(label) + '<input name="value" maxlength="500" value="' +
            esc(initial) + '" required></label><button class="btn lime" type="submit">Підтвердити</button></form>';
        dialog.showModal(); dialog.onclose = () => resolve(null);
        $('confirm-form').onsubmit = event => {
            event.preventDefault(); const value = event.target.elements.value.value.trim();
            dialog.onclose = null; dialog.close(); resolve(value);
        };
    });
}
function confirmAction(title, message, action = 'Підтвердити') {
    return new Promise(resolve => {
        const dialog = $('confirm-dialog');
        dialog.innerHTML = '<div class="dialog-head"><h2>' + esc(title) + '</h2>' + close('confirm-dialog') +
            '</div><p>' + esc(message) + '</p><form id="confirm-action"><button class="btn lime" type="submit">' +
            esc(action) + '</button></form>';
        dialog.showModal(); dialog.onclose = () => resolve(false);
        $('confirm-action').onsubmit = event => {
            event.preventDefault(); dialog.onclose = null; dialog.close(); resolve(true);
        };
    });
}
function timers() {
    const now = Date.now() + state.offset;
    document.querySelectorAll('[data-expires]').forEach(el => {
        const seconds = Math.max(0, Math.ceil((new Date(el.dataset.expires) - now) / 1000));
        el.textContent = seconds>86400?Math.floor(seconds/86400)+' д '+Math.floor(seconds%86400/3600)+' год':seconds>3600?Math.floor(seconds/3600)+' год '+Math.floor(seconds%3600/60)+' хв':String(Math.floor(seconds/60)).padStart(2,'0')+':'+String(seconds%60).padStart(2,'0');
    });
    document.querySelectorAll('[data-entry]').forEach(el => {
        const seconds = el.dataset.coveredUntil ? Math.max(0, (now - new Date(el.dataset.coveredUntil)) / 1000) :
            Math.max(1, (now - new Date(el.dataset.entry)) / 1000);
        if(Number(el.dataset.billingVersion)>=1){
            const entry=new Date(el.dataset.entry).getTime(),boundary=el.dataset.plannedEnd?new Date(el.dataset.plannedEnd).getTime():now;
            let regular=el.dataset.coveredUntil?0:Math.max(0,Math.ceil((Math.min(now,boundary)-entry)/60000));
            let late=el.dataset.plannedEnd?Math.max(0,Math.ceil((now-Math.max(entry,boundary))/60000)):0;
            if(Number(el.dataset.billingVersion)>=2&&!el.dataset.coveredUntil){
                const total=Math.max(1,Math.ceil((now-entry)/60000));
                regular=el.dataset.plannedEnd?Math.min(total,Math.max(0,Math.ceil((boundary-entry)/60000))):total;
                late=total-regular;
            }
            if(!el.dataset.coveredUntil&&regular+late===0)regular=1;
            const round=v=>Math.round((v+Number.EPSILON)*100)/100;
            el.textContent=money(round(regular*Number(el.dataset.rate)/60)+round(late*Number(el.dataset.rate)*4/60))+' ₴';return;
        }
        const minutes = Math.ceil(seconds / 60);
        el.textContent = money(Math.round(minutes * Number(el.dataset.rate) / 60 * 100) / 100) + ' ₴';
    });
}

document.addEventListener('submit', async event => {
    const form = event.target;
    if (!['search-form', 'auth-form', 'vehicle-form'].includes(form.id)) return;
    event.preventDefault();
    const submit = form.querySelector('[type="submit"]'); submit.disabled = true;
    try {
        const values = Object.fromEntries(new FormData(form));
        if (form.id === 'search-form') { state.q = values.q.trim(); state.type = values.type; state.rate = values.rate; await homeData(); }
        if (form.id === 'auth-form') {
            await api(form.dataset.register === 'true' ? '/auth/register' : '/auth/login', values);
            $('auth-dialog').close(); await session(); await route(); toast('Вхід успішний.');
        }
        if (form.id === 'vehicle-form') { await api('/vehicles', values); await profile(); toast('Автомобіль збережено.'); }
    } catch (error) {
        if (form.id === 'auth-form') $('auth-error').textContent = error.message; else toast(error.message, true);
    } finally { submit.disabled = false; }
});
document.addEventListener('change', async event => {
    try {
        if (event.target.id === 'city-select') {
            state.cityId = Number(event.target.value);
            Object.assign(state, { q: '', near: null, type: '', rate: '' });
            try { localStorage.setItem('rush-city', String(state.cityId)); } catch {}
            if (location.hash === '#home' || !location.hash) await route(); else location.hash = 'home';
        }
        if (event.target.closest('#search-form')?.id === 'search-form' && event.target.tagName === 'SELECT') $('search-form').requestSubmit();
        if (['sort', 'filter-free', 'filter-covered', 'filter-favorites'].includes(event.target.id)) {
            if (event.target.id === 'filter-favorites' && event.target.checked && !state.user) {
                event.target.checked = false; openAuth(); return;
            }
            state.sort = $('sort').value; state.onlyFree = $('filter-free').checked;
            state.covered = $('filter-covered').checked; state.favorites = $('filter-favorites').checked;
            await homeData();
        }
    } catch (error) { toast(error.message, true); }
});
document.addEventListener('click', async event => {
    const target = event.target.closest('[data-action]');
    if (!target) return;
    const action = target.dataset.action, id = Number(target.dataset.id);
    if (['manage-', 'catalog-', 'zone-', 'membership-', 'journey-', 'finance-', 'completion-', 'hardening-'].some(prefix => action.startsWith(prefix))) return;
    try {
        if (action === 'close') { $(target.dataset.id).close(); return; }
        if (action === 'auth' || action === 'register') { openAuth(action === 'register'); return; }
        if (action === 'zone') { await openZone(id); return; }
        if (action === 'reload') { location.reload(); return; }
        if (action === 'reset') { Object.assign(state, { q: '', type: '', rate: '', near: null, favorites: false, covered: false, onlyFree: false, sort: 'free' }); await home(); return; }
        if (action === 'receipt') { receipt(id); return; }
        if (action === 'print') { window.print(); return; }
        if (action === 'geo') {
            navigator.geolocation?.getCurrentPosition(async position => {
                const lat = position.coords.latitude, lng = position.coords.longitude;
                const nearest = [...state.cities].sort((a, b) =>
                    Math.hypot(a.latitude - lat, (a.longitude - lng) * .65) - Math.hypot(b.latitude - lat, (b.longitude - lng) * .65))[0];
                state.cityId = nearest.id; state.near = { lat, lng }; state.q = ''; state.sort = 'distance';
                try { await home(); header(); } catch (error) { toast(error.message, true); }
            }, () => toast('Геолокація недоступна. Введіть адресу або оберіть район.', true), { timeout: 10000 });
            return;
        }
        target.disabled = true;
        if (action === 'cancel') {
            if (!await confirmAction('Скасувати бронювання?', 'До завершення вікна прибуття штрафу немає. Гарантійні кошти розблокуються, історія збережеться.', 'Скасувати бронювання')) return;
            await api('/bookings/' + id + '/cancel', {}); toast('Бронювання скасовано без оплати.');
        }
        if (action === 'arrival') { await api('/bookings/' + id + '/arrival', {}); toast('Прибуття підтверджено. Тепер можна заїжджати.'); }
        if (action === 'demo-enter' || action === 'demo-exit') {
            await api('/demo/sensor', { occupied: action === 'demo-enter' });
            toast('Сигнал надіслано. Очікуємо 5 секунд стабільного стану.');
        }
        if (action === 'pay') { await api('/sessions/' + id + '/pay', {}); toast('Розрахунок із балансу виконано. Непокритий залишок показується як борг.'); }
        if (action === 'logout') { await api('/auth/logout', {}); await session(); if (location.hash !== '#home') location.hash = 'home'; }
        await route();
    } catch (error) { toast(error.message, true); }
    finally { target.disabled = false; }
});

let refresh;
function changed() {
    clearTimeout(refresh);
    refresh = setTimeout(async () => {
        if (document.querySelector('dialog[open]')||supportHasDraft()) return;
        try {
            const current = location.hash.slice(1) || 'home';await financeBadge(context());
            if(current!==(location.hash.slice(1)||'home'))return;
            if (current === 'home') await homeData();
            if (current === 'trips') await trips();
            if (current === 'support') await refreshTicketPanel();
            if (current === 'leases') await renderMemberships(context());
            if (current === 'operator') await refreshManagement();
            if(current==='service'&&!formHasDraft()&&!document.activeElement?.closest('form'))await renderFinance('service',context());
            if(current==='profile'&&$('profile-sharing'))$('profile-sharing').innerHTML=await sharingMarkup(context());
            if (current === 'profile' && $('profile-support')) $('profile-support').innerHTML = await ticketMarkup(context())+await supportMarkup(context());
        } catch {}
    }, 350);
}
window.addEventListener('hashchange', () => {
    document.querySelectorAll('dialog[open]').forEach(dialog => dialog.close());
    window.scrollTo({ top: 0 }); route();
});
setInterval(timers, 1000);
async function reconnect(){
    state.cities=await api('/cities');
    if(!state.cities.some(c=>c.id===state.cityId))state.cityId=state.cities[0]?.id;
    await session();await route();
}
startSync({onChange:changed,onRecover:reconnect,canRecover:()=>!supportHasDraft()});
try {
    state.cities = await api('/cities');
    if (!state.cities.some(c => c.id === state.cityId)) state.cityId = state.cities[0].id;
    await session(); await route();

} catch (error) { $('main').innerHTML = empty('Сервер поки недоступний', error.message, button('Спробувати ще', 'reload', '', 'light')); }
document.querySelector('.skip-link').addEventListener('click', event => {
    event.preventDefault(); $('main').focus(); $('main').scrollIntoView({ block: 'start' });
});
