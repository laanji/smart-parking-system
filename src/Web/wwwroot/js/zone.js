import {localInput,toUtc} from './finance.js?v=20261210-consistency3';
let ctx;
let selection = { mode: 'hour', start: '', quote: null, error: '', loading: false };
let quoteVersion = 0;
const $ = id => document.getElementById(id);
const types = { Standard: 'Звичайне', Charging: 'Зарядка', Accessible: 'Доступне' };

export async function openZone(context, id, options = {}) {
    ctx = context; quoteVersion++;
    const { api, state, today } = ctx;
    state.zone = await api('/zones/' + id);
    state.profile = state.user ? await api('/profile') : null;
    state.parkingReadiness=state.user?await api('/account/readiness'):null;
    state.spot = options.spotId ? state.zone.spots.find(s => s.id === options.spotId) : null;
    selection = { mode: options.mode || 'hour', start: options.start || today(), quote: null, error: '', loading: false, vehicleId: options.vehicleId || state.profile?.account.defaultVehicleId || state.profile?.vehicles[0]?.id, end:localInput(Date.now()+7200000), arrival:localInput(Date.now()+3600000), requestId:crypto.randomUUID() };
    render();
    $('zone-dialog').showModal();
    if (state.spot) await quote();
}

function render() {
    const { state, esc, money, labels, close, button, today, mapLink, calendarDate } = ctx;
    const { zone, spots } = state.zone;
    const vehicles = state.profile?.vehicles || [];
    const monthly = selection.mode === 'month';
    const vehicleSelect = '<label>Автомобіль'+(zone.hasEntryCamera?' · номер потрібен для в’їзду':' · необов’язково')+'<select name="vehicle" aria-label="Автомобіль"><option value="">Без прив’язки автомобіля</option>' +
        vehicles.map(v => '<option value="' + v.id + '" ' + (v.id === Number(selection.vehicleId) ? 'selected' : '') + '>' + esc(v.plate + (v.label?' · '+v.label:'')) + '</option>').join('') + '</select></label>';
    const canSelect = spot => monthly || selection.mode==='scheduled' ? !spot.isBlocked : spot.status === 'Free';
    const price = monthly ? (selection.quote?.price ?? zone.monthlyRate) : (selection.quote?.hourlyRate??zone.hourlyRate);
    $('zone-dialog').innerHTML = `
        <div class="dialog-head"><div><span class="eyebrow">${esc(zone.cityName + ' · ' + zone.district)}</span>
        <h2>${esc(zone.name)}</h2><p>${esc(zone.address)}</p>${zone.maintenanceEndsAt?'<p class="maintenance-note">⚒ Роботи: '+ctx.date(zone.maintenanceStartsAt)+' — '+ctx.date(zone.maintenanceEndsAt)+'<br>'+esc(zone.maintenanceReason)+'</p>':''}
        <a class="text-link" href="${mapLink(zone.latitude, zone.longitude)}" target="_blank" rel="noopener">Маршрут до в’їзду ↗</a>
        </div>${close('zone-dialog')}</div>
        <div class="booking-tabs" role="group" aria-label="Тривалість паркування">
        ${button('Зараз', 'zone-mode', 'hour', selection.mode==='hour' ? 'lime' : 'light')}
        ${button('На дату', 'zone-mode', 'scheduled', selection.mode==='scheduled'?'lime':'light')}
        ${button('До виїзду','zone-mode','open',selection.mode==='open'?'lime':'light')}
        ${zone.monthlyRate != null ? button('На місяць', 'zone-mode', 'month', monthly ? 'lime' : 'light') : ''}
        </div>
        <div class="zone-layout"><div><div class="spot-grid">
        ${spots.map(s => `<button type="button" class="spot ${s.status}${state.spot?.id === s.id ? ' selected' : ''}"
            data-action="zone-spot" data-id="${s.id}" ${canSelect(s) ? '' : 'disabled'}
            title="${esc((s.isBlocked?s.blockReason:s.status==='Unknown'?'Обладнання не підтверджує доступність місця':labels[s.status])+(s.nextBookingAt?' · Наступне прибуття: '+ctx.date(s.nextBookingAt):'')+(s.nextLeaseAt?' · Абонемент із '+ctx.date(s.nextLeaseAt):''))}" aria-label="${esc(s.number + ', ' + types[s.typeCode] + ', ' + labels[s.status])}">
            ${esc(s.number)}<span>${esc(types[s.typeCode])}</span></button>`).join('')}
        </div><div class="spot-legend"><span><i></i>Вільне</span><span><i class="reserved"></i>Резерв / оренда</span>
        <span><i class="busy"></i>Зайняте</span><span><i class="off"></i>Недоступне</span></div>
        <p class="zone-note">${esc(zone.description)}</p><p class="zone-note">Індивідуальний блокіратор · датчик зайнятості · заїзна кишеня${zone.hasEntryCamera?' · камера на в’їзді':''}</p>
        ${monthly ? '<p class="zone-note">Для майбутньої дати можна перевірити й зараз зайняте місце. Перетини договорів перевіряються окремо.</p>' : ''}
        </div><form id="${monthly ? 'lease-purchase-form' : 'booking-form'}" class="booking-summary">
        <div class="price">${money(price)} <small>${monthly ? '₴ / календарний місяць' : '₴/год'}</small></div>
        <p class="small muted">${monthly ? 'Конкретне місце вашого профілю. Автомобіль можна обирати перед кожним заїздом.' : (selection.mode==='open'?'Зараз: стандартна похвилинна оплата до виїзду. Майбутні інтервали цього місця поки недоступні.':'Прибуття протягом 15 хвилин. Оплата за фактичні хвилини; після погодженого завершення — тариф ×4.')}</p>
        <div class="summary-line"><span>Місце</span><strong>${state.spot ? esc(state.spot.number) : 'Оберіть на схемі'}</strong></div>
        ${selection.mode==='scheduled'?'<label>Прибуття, час Києва<input id="booking-arrival" type="datetime-local" value="'+selection.arrival+'" required></label>':''}
        ${!monthly&&selection.mode!=='open'?'<label>Завершення, час Києва<input id="booking-end" type="datetime-local" value="'+selection.end+'" required></label>':''}
        ${monthly ? '<label>Початок оренди<input id="lease-start" name="startDate" type="date" min="' + today() + '" value="' + selection.start + '" required></label>' : ''}
        ${monthly && selection.quote ? '<div class="quote-box"><strong>' + calendarDate(selection.quote.startDate) + ' — ' +
            calendarDate(selection.quote.endDate) + '</strong><p>До 00:00 останньої вказаної дати · ' + selection.quote.days + ' днів.</p><strong>' +
            money(selection.quote.price) + ' ₴ до тестової оплати</strong></div>' : ''}
        ${!monthly?'<div class="quote-box"><div class="summary-line"><span>Гарантійний резерв</span><strong>'+money(selection.quote?.guarantee??zone.hourlyRate*4)+' ₴</strong></div><div class="summary-line"><span>Штраф за неявку</span><strong>'+money(selection.quote?.noShowFee??zone.hourlyRate)+' ₴</strong></div><p class="small">Це забезпечення оплати, а не плата за чотири години. До завершення вікна можна скасувати без штрафу. Якщо сервіс недоступний — штрафу немає.</p><p class="small">Кожна хвилина враховується один раз від моменту заїзду. Розпочата звичайна хвилина не переоцінюється при переході на ×4.</p></div>':''}
        ${selection.loading ? '<p class="small muted">Перевіряємо період…</p>' : ''}
        <p class="form-error" role="alert">${esc(selection.error)}</p>
        ${state.user ? vehicleSelect + '<button class="btn lime" type="submit" ' +
            (!state.spot || !selection.quote || selection.loading || !state.parkingReadiness?.ready ? 'disabled' : '') + '>' +
            (monthly ? 'Оформити абонемент' : 'Забронювати місце') + '</button>'
            : '<p class="small">Увійдіть, щоб закріпити місце за собою.</p>' + button('Увійти', 'zone-auth', '', 'lime')}
        ${state.user&&!state.parkingReadiness?.ready?'<p class="review-note">Перед бронюванням підтвердьте пошту та перевірте тестову картку. <a href="#wallet">Налаштувати оплату →</a></p>':''}
        <p class="zone-note">${monthly ? 'До початку — повне повернення. Після початку — за невикористані повні дні. Протягом 10 хвилин до першого заїзду можна скасувати покупку повністю.' :
            'Зупиніться у заїзній кишені, відкрийте своє місце та дочекайтеся підтвердження пристрою. Після заїзду облік триває до виїзду. Якщо попереднє авто не звільнило місце, зверніться для заміни або скасуйте без штрафу. <a href="#wallet">Поповнити баланс →</a>'}</p>
        </form></div>`;
}

async function quote() {
    const token = ++quoteVersion;
    selection.quote = null;
    selection.error = '';
    if (!ctx.state.spot) { render(); return; }
    selection.loading = true; render();
    try {
        const monthly=selection.mode==='month';
        const params=monthly?{spotId:ctx.state.spot.id,startDate:selection.start}:{spotId:ctx.state.spot.id};
        if(selection.mode==='scheduled')params.arrivalAt=toUtc(selection.arrival);
        if(!monthly){params.openEnded=selection.mode==='open';if(selection.mode!=='open')params.endsAt=toUtc(selection.end);}
        const result=await ctx.api((monthly?'/leases/quote?':'/bookings/quote?')+new URLSearchParams(params));
        if (token === quoteVersion) selection.quote = result;
    } catch (error) {
        if (token === quoteVersion) selection.error = error.message;
    } finally {
        if (token === quoteVersion) { selection.loading = false; render(); }
    }
}

document.addEventListener('click', async event => {
    if(event.target.closest('#zone-dialog a[href^="#"]'))$('zone-dialog').close();
    const button = event.target.closest('[data-action^="zone-"]');
    if (!button || !ctx) return;
    if (button.dataset.action === 'zone-auth') {
        $('zone-dialog').close(); ctx.openAuth(); return;
    }
    if (button.dataset.action === 'zone-mode') {
        selection.mode = button.dataset.id; selection.quote = null; selection.error = '';
        quoteVersion++; ctx.state.spot = null; render(); return;
    }
    ctx.state.spot = ctx.state.zone.spots.find(s => s.id === Number(button.dataset.id));
    selection.requestId=crypto.randomUUID();await quote();
});
document.addEventListener('change', async event => {
    if (!ctx) return;
    if(event.target.name==='vehicle' && event.target.closest('#zone-dialog')) {
        selection.vehicleId=Number(event.target.value);selection.requestId=crypto.randomUUID();return;
    }
    if(event.target.id==='booking-end'){selection.end=event.target.value;selection.requestId=crypto.randomUUID();await quote();return;}
    if(event.target.id==='booking-arrival'){selection.arrival=event.target.value;if(toUtc(selection.end)<=toUtc(selection.arrival))selection.end=localInput(new Date(toUtc(selection.arrival)).getTime()+7200000);selection.requestId=crypto.randomUUID();await quote();return;}
    if (event.target.id !== 'lease-start') return;
    selection.start = event.target.value;
    await quote();
});
document.addEventListener('submit', async event => {
    const form = event.target;
    if (!['booking-form', 'lease-purchase-form'].includes(form.id) || !ctx) return;
    event.preventDefault();
    const submit = form.querySelector('[type="submit"]');
    const vehicle = form.elements.vehicle.value?Number(form.elements.vehicle.value):null;
    submit.disabled = true;
    try {
        if (form.id === 'booking-form') {
            if(!await ctx.confirm('Підтвердити бронювання?', 'Гарантійний резерв '+ctx.money(selection.quote.guarantee)+' ₴. За неявку без скасування протягом 15 хвилин від обраного часу — '+ctx.money(selection.quote.noShowFee)+' ₴. До завершення вікна можна скасувати без штрафу. Оплата за початі хвилини одним відліком від заїзду. Розпочата звичайна хвилина зберігає ціну; наступні хвилини перевищення — ×4. Для інтервальної броні після погодженого завершення — тариф ×4; для режиму «До виїзду» діє стандартна ставка.', 'Зарезервувати'))return;
            const body={spotId:ctx.state.spot.id,vehicleId:vehicle,arrivalAt:selection.mode==='scheduled'?toUtc(selection.arrival):null,requestId:selection.requestId,expectedRate:selection.quote.hourlyRate,endsAt:selection.mode==='open'?null:toUtc(selection.end),openEnded:selection.mode==='open'};
            try{await ctx.api('/bookings',body);}catch(error){try{await ctx.api('/bookings/request/'+selection.requestId);}catch{throw error;}}
            ctx.toast('Місце зарезервовано. Гарантійні кошти тимчасово заблоковані.');
        } else {
            const agreed = await ctx.confirm('Оформити абонемент?',
                'Місце ' + ctx.state.spot.number + '. Тестова оплата ' + ctx.money(selection.quote.price) +
                ' ₴. Реальні гроші не списуються. Умови скасування показані в замовленні.', 'Оформити');
            if (!agreed) return;
            await ctx.api('/leases', { spotId: ctx.state.spot.id, vehicleId: vehicle, startDate: selection.start, expectedPrice: selection.quote.price });
            ctx.toast('Абонемент оформлено. Квитанція збережена.');
        }
        $('zone-dialog').close();
        if (form.id === 'lease-purchase-form') location.hash = 'leases';
        else location.hash='trips';
    } catch (error) {
        const box = form.querySelector('.form-error');
        if (box) box.textContent = error.message;
    } finally { submit.disabled = false; }
});
