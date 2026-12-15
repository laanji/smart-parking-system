import {openTimeline} from './timeline.js?v=20261210-consistency3';
import { renderCatalog } from './catalog.js?v=20261210-consistency3';
let ctx, operatorCity = null, operatorZone = '', operatorPage = 0;
const $ = id => document.getElementById(id);
const incidents = { UnauthorizedParking: 'Невстановлений заїзд', NoShow: 'Неявка', SensorOffline: 'Датчик без зв’язку', UserReport: 'Звернення водія' };
const roles = { Driver: 'Водій', Operator: 'Оператор', Administrator: 'Адміністратор' };

export async function renderManagement(route, context) {
    ctx = context;
    if (route === 'reports') await reports();
    else if (route === 'settings') await settings();
    else await operator();
}
async function operator() {
    const { api, state, heading, esc, button, date } = ctx;
    state.operator = await api('/operator/overview');
    state.operatorLeases = await api('/operator/leases');
    operatorCity ??= state.cityId;
    const zones = [...new Map(state.operator.sensors.filter(s => !operatorCity || s.cityId === Number(operatorCity))
        .map(s => [s.zoneId, s.zoneName])).entries()];
    if (operatorZone && !zones.some(([id]) => id === Number(operatorZone))) operatorZone = '';
    $('main').innerHTML = heading('Пульт оператора', 'Стан місць, обладнання та звернення водіїв.') +
        '<section class="panel"><h2>Місця й датчики</h2><div class="operator-filters">' +
        '<label>Місто<select id="operator-city" aria-label="Місто оператора"><option value="0">Усі міста</option>' +
        state.cities.map(c => '<option value="' + c.id + '">' + esc(c.name) + '</option>').join('') + '</select></label>' +
        '<label>Парковка<select id="operator-zone" aria-label="Парковка оператора"><option value="">Усі парковки</option>' +
        zones.map(([id, name]) => '<option value="' + id + '">' + esc(name) + '</option>').join('') +
        '</select></label></div><div id="sensor-table"></div></section>' +
        '<section class="panel"><h2>Інциденти та звернення</h2>' +
        (!state.operator.incidents.length ? '<p class="muted">Немає інцидентів.</p>' :
        '<div class="table-wrap"><table><thead><tr><th>Подія</th><th>Місце</th><th>Час</th><th>Рішення</th></tr></thead><tbody>' +
        state.operator.incidents.map(i => '<tr><td><strong>' + esc(incidents[i.type]) + '</strong>' +
            (i.description ? '<br>' + esc(i.description) : '') + '</td><td>' + esc(i.zoneName + ' · ' + i.spotNumber) +
            '</td><td class="nowrap">' + date(i.createdAt) + '</td><td>' +
            (i.resolvedAt ? esc(i.resolution) : button('Опрацювати', 'manage-resolve', i.id, 'compact light')) + '</td></tr>').join('') +
        '</tbody></table></div>') + '</section><section class="panel"><h2>Чинні та майбутні абонементи</h2>' +
        '<p class="small muted">Скасування оператором повертає повну сплачену суму. Спочатку має завершитися відкрита стоянка.</p>' +
        leaseTable() + '</section><section class="panel"><h2>Журнал дій</h2><div class="table-wrap"><table><thead><tr>' +
        '<th>Час</th><th>Хто</th><th>Дія</th></tr></thead><tbody>' +
        state.operator.audit.map(a => '<tr><td class="nowrap">' + date(a.createdAt) + '</td><td>' + esc(a.actor || 'Система') +
            '</td><td>' + esc(a.detail) + '</td></tr>').join('') + '</tbody></table></div></section>';
    $('operator-city').value = String(operatorCity);
    $('operator-zone').value = String(operatorZone);
    sensorTable();
}
function sensorTable() {
    const { state, esc, date, button, badge } = ctx;
    const rows = state.operator.sensors.filter(s => (!operatorCity || s.cityId === Number(operatorCity)) &&
        (!operatorZone || s.zoneId === Number(operatorZone)));
    const pages = Math.max(1, Math.ceil(rows.length / 40));
    operatorPage = Math.min(operatorPage, pages - 1);
    $('sensor-table').innerHTML = '<div class="table-wrap"><table><thead><tr><th>Місце</th><th>Стан</th><th>Датчик</th>' +
        '<th>Доступність</th><th>Демо-сигнал</th></tr></thead><tbody>' +
        rows.slice(operatorPage * 40, (operatorPage + 1) * 40).map(s =>
            '<tr><td>'+button('Історія місця','manage-timeline',s.id,'compact light')+'<br><strong>' + esc(s.zoneName) + '</strong><br>' + esc(s.number) + '</td><td>' + badge(s.status) +
            (s.isBlocked ? '<br><span class="small">' + esc(s.blockReason) + '</span>' : '') +
            '</td><td>' + (s.sensorId ? esc(s.serialNumber) : 'Не підключено') +
            '<br><span class="small muted">' + date(s.lastSeenAt) + '</span></td><td>' +
            button(s.isBlocked ? 'Розблокувати' : 'Блокувати', 'manage-block', s.id, 'compact light') + ' ' +
            (s.sensorId ? button(s.isEnabled ? 'Вимкнути датчик' : 'Увімкнути датчик', 'manage-enabled', s.sensorId, 'compact outline') : '') +
            '</td><td>' + (s.sensorId ? button(s.rawOccupied ? 'Виїзд' : 'Заїзд', 'manage-simulate', s.sensorId, 'compact lime') : '—') +
            '</td></tr>').join('') + '</tbody></table></div><div class="table-pagination">' +
        '<span>' + rows.length + ' місць · сторінка ' + (operatorPage + 1) + ' із ' + pages + '</span>' +
        (operatorPage ? button('Назад', 'manage-page', -1, 'compact light') : '') +
        (operatorPage + 1 < pages ? button('Далі', 'manage-page', 1, 'compact light') : '') + '</div>';
}
function leaseTable() {
    const { state, esc, money, calendarDate, button } = ctx;
    const leases = state.operatorLeases.filter(l => ['Active', 'Upcoming'].includes(l.state) &&
        (!operatorCity || l.cityId === Number(operatorCity)));
    if (!leases.length) return '<p class="muted">У вибраному місті немає чинних абонементів.</p>';
    return '<div class="table-wrap"><table><thead><tr><th>Місце</th><th>Водій</th><th>Період</th><th>Оплата</th><th></th></tr></thead><tbody>' +
        leases.slice(0, 50).map(l => '<tr><td>' + esc(l.zoneName + ' · ' + l.spotNumber) + '</td><td>' +
            esc(l.driverName + ' · ' + l.plate) + '</td><td>' + calendarDate(l.startDate) + ' — ' + calendarDate(l.endDate) +
            '</td><td>' + money(l.price) + ' ₴</td><td>' + button('Скасувати з поверненням', 'manage-lease-cancel', l.id, 'compact outline') +
            '</td></tr>').join('') + '</tbody></table></div>';
}
async function settings() {
    $('main').innerHTML = ctx.heading('Керування', 'Парковки, обладнання, тарифи та службові доступи.') +
        '<div id="catalog-settings"></div><div id="admin-settings"></div>';
    await renderCatalog(ctx); await admin();
}
async function admin() {
    const { api, state, esc, money, button } = ctx;
    state.users = await api('/admin/users');
    const zones = state.catalog.zones.filter(z => z.isActive);
    $('admin-settings').innerHTML = '<section class="panel"><h2>Погодинні тарифи</h2>' +
        '<p class="small muted">Нові заїзди отримають нову ставку. Відкриті сесії зберігають свою. Місячна ціна змінюється в параметрах парковки й не впливає на придбані абонементи.</p>' +
        '<div class="table-wrap"><table><thead><tr><th>Парковка</th><th>За годину</th><th></th></tr></thead><tbody>' +
        zones.map(z => '<tr><td>' + esc(z.name) + '</td><td>' + money(z.hourlyRate) + ' ₴</td><td>' +
            button('Змінити', 'manage-tariff', z.id, 'compact light') + '</td></tr>').join('') + '</tbody></table></div></section>' +
        '<section class="panel"><h2>Користувачі та права</h2><div class="table-wrap"><table><thead><tr><th>Користувач</th><th>Ролі</th><th>Доступ</th></tr></thead><tbody>' +
        state.users.map(u => '<tr><td><strong>' + esc(u.fullName) + '</strong><br>' + esc(u.email) + '</td><td>' +
            esc(u.roles.split(',').map(r => roles[r]).join(', ')) + '</td><td>' +
            (u.id === state.user.id ? '<span class="small muted">Ваш профіль</span>' :
                button(u.isBlocked ? 'Розблокувати' : 'Заблокувати', 'manage-user-block', u.id, 'compact light') + ' ' +
                button('Права оператора', 'manage-role', u.id, 'compact outline')) + '</td></tr>').join('') + '</tbody></table></div></section>';
}
async function reports() {
    const today = ctx.today();
    const first = new Date(today + 'T12:00:00Z'); first.setUTCDate(first.getUTCDate() - 29);
    $('main').innerHTML = ctx.heading('Парковки в цифрах', 'Заїзди, стоянки, абонементи та повернення.') +
        '<section class="panel"><form id="reports-form" class="inline-form">' +
        '<label>Місто<select name="cityId" aria-label="Місто звіту"><option value="">Усі міста</option>' +
        ctx.state.cities.map(c => '<option value="' + c.id + '">' + ctx.esc(c.name) + '</option>').join('') + '</select></label>' +
        '<label>Від<input name="from" type="date" value="' + first.toISOString().slice(0, 10) + '" required></label>' +
        '<label>До включно<input name="to" type="date" value="' + today + '" required></label>' +
        '<button class="btn" type="submit">Застосувати</button><a id="report-export" class="btn outline">Події CSV</a></form>' +
        '<p class="report-rules">Дати включні, за часом Києва. Заїзди — за початком сесії, нарахування — за виїздом. ' +
        'Оплати стоянок і абонементів — за часом платежу, повернення — за часом повернення. Поповнення балансу не є доходом парковки. Штрафи входять в отримані кошти. CSV використовує той самий період.</p></section>' +
        '<div id="report-content"></div>';
    await loadReports();
}
async function loadReports() {
    const { api, money, esc } = ctx;
    const form = $('reports-form');
    const query = new URLSearchParams({ from: form.elements.from.value, to: form.elements.to.value });
    if (form.elements.cityId.value) query.set('cityId', form.elements.cityId.value);
    $('report-export').removeAttribute('href'); $('report-export').setAttribute('aria-disabled', 'true');
    $('report-content').innerHTML = '<p class="muted">Завантажуємо звіт…</p>';
    const report = await api('/operator/reports?' + query);
    $('report-export').href = '/api/operator/reports.csv?' + query;
    $('report-export').setAttribute('aria-disabled', 'false');
    const total = field => report.zones.reduce((sum, z) => sum + z[field], 0);
    const received = total('received'), refunds = total('refunded');
    const max = Math.max(1, ...report.hours.map(h => h.arrivals));
    const stat = (value, label) => '<div class="stat-card"><strong>' + value + '</strong><span>' + label + '</span></div>';
    $('report-content').innerHTML = '<div class="stat-grid report-stats">' +
        stat(total('sessions'), 'заїздів') + stat(money(total('assessed')) + ' ₴', 'нараховано за стоянки') +
        stat(money(total('leaseReceived')) + ' ₴', 'з оплат абонементів') + stat(money(received) + ' ₴', 'отримано всього') +
        stat(money(refunds) + ' ₴', 'повернуто') + stat(money(received - refunds) + ' ₴', 'чисті надходження') +
        '</div><p class="small muted">' + report.totals.bookings + ' нових бронювань · ' + report.totals.openIncidents +
        ' неопрацьованих інцидентів зараз · '+money(total('fineReceived'))+' ₴ отримано за неявки</p><section class="panel chart-wrap"><h2>Заїзди за годинами</h2>' +
        '<p class="small muted">Час Києва. Включено заїзди без бронювання.</p><div class="chart" role="img" aria-label="Розподіл заїздів за годинами">' +
        report.hours.map(h => '<div class="chart-column" style="height:' + Math.max(2, h.arrivals / max * 125) +
            'px" title="' + h.hour + ':00 — ' + h.arrivals + ' заїздів">' + (h.hour % 3 === 0 ? '<span>' + h.hour + '</span>' : '') + '</div>').join('') +
        '</div></section><section class="panel"><h2>За парковками</h2><div class="table-wrap"><table><thead><tr><th>Парковка</th>' +
        '<th>Заїздів</th><th>Нараховано</th><th>Отримано</th><th>Повернуто</th><th>Чисті</th></tr></thead><tbody>' +
        report.zones.map(z => '<tr><td><strong>' + esc(z.name) + '</strong><br><span class="small muted">' +
            esc(z.cityName) + (z.isActive ? '' : ' · архів') + '</span></td><td>' + z.sessions + '</td><td>' + money(z.assessed) +
            ' ₴</td><td>' + money(z.received) + ' ₴</td><td>' + money(z.refunded) + ' ₴</td><td>' +
            money(z.received - z.refunded) + ' ₴</td></tr>').join('') + '</tbody></table></div></section>';
}
document.addEventListener('change', async event => {
    if (!ctx) return;
    if (event.target.id === 'operator-city') { operatorCity = Number(event.target.value); operatorZone = ''; operatorPage = 0; await operator(); }
    if (event.target.id === 'operator-zone') { operatorZone = event.target.value; operatorPage = 0; sensorTable(); }
});
document.addEventListener('submit', async event => {
    if (event.target.id !== 'reports-form') return;
    event.preventDefault();
    try { await loadReports(); } catch (error) {
        $('report-content').innerHTML = ctx.empty('Не вдалося сформувати звіт', error.message);
    }
});
document.addEventListener('click', async event => {
    const b = event.target.closest('[data-action^="manage-"]');
    if (!b || !ctx) return;
    const { api, state, ask, toast, route } = ctx;
    const action = b.dataset.action, id = Number(b.dataset.id);
    b.disabled = true;
    try {
        if(action==='manage-timeline'){await openTimeline(ctx,id);return;}
        if (action === 'manage-page') { operatorPage += id; sensorTable(); return; }
        if (action === 'manage-block') {
            const s = state.operator.sensors.find(s => s.id === id);
            const reason = s.isBlocked ? '' : await ask('Заблокувати місце', 'Причина блокування');
            if (reason === null) return;
            await api('/operator/spots/' + id + '/block', { blocked: !s.isBlocked, reason });
        }
        if (action === 'manage-enabled' || action === 'manage-simulate') {
            const s = state.operator.sensors.find(s => s.sensorId === id);
            if (action === 'manage-enabled') await api('/operator/sensors/' + id + '/enabled', { enabled: !s.isEnabled });
            else {
                await api('/operator/sensors/' + id + '/simulate', { occupied: !s.rawOccupied });
                toast('Сигнал надіслано. Стабілізація — 5 секунд.');
            }
        }
        if (action === 'manage-resolve') {
            const resolution = await ask('Опрацювати інцидент', 'Що зроблено? Відповідь побачить автор звернення.');
            if (!resolution) return;
            await api('/operator/incidents/' + id + '/resolve', { resolution });
        }
        if (action === 'manage-tariff') {
            const value = await ask('Новий тариф', 'Гривень за годину');
            if (value === null) return;
            const rate = Number(value.replace(',', '.'));
            if (!Number.isFinite(rate)) throw new Error('Вкажіть число.');
            await api('/admin/zones/' + id + '/tariff', { rate }); toast('Тариф оновлено.');
        }
        if (action === 'manage-lease-cancel') {
            const lease = state.operatorLeases.find(l => l.id === id);
            const reason = await ask('Скасувати з поверненням ' + ctx.money(lease.price) + ' ₴', 'Причина скасування оператором');
            if (!reason) return;
            await api('/operator/leases/' + id + '/cancel', { reason }); toast('Абонемент скасовано, суму повернено в тестовому режимі.');
        }
        if (action === 'manage-user-block' || action === 'manage-role') {
            const user = state.users.find(u => u.id === id);
            await api('/admin/users/' + id, { blocked: action === 'manage-user-block' ? !user.isBlocked : user.isBlocked,
                role: action === 'manage-role' ? 'Operator' : '', grant: !user.roles.includes('Operator') });
            toast('Доступ оновлено.');
        }
        await route();
    } catch (error) { toast(error.message, true); }
    finally { b.disabled = false; }
});
export async function refreshManagement() {
    if (!ctx || !$('operator-zone')) return;
    await operator();
}
