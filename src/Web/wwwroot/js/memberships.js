let ctx;
const $ = id => document.getElementById(id);

export async function renderMemberships(context) {
    ctx = context;
    const rulesOpen = document.querySelector('.membership-rules')?.open;
    const demoOpen = document.querySelector('.demo-controls')?.open;
    const { state, api, heading, empty, button, esc, money, calendarDate, badge, activeMarkup } = ctx;
    if (!state.user) {
        $('main').innerHTML = heading('Абонементи', 'Своє місце на календарний місяць.') +
            empty('Увійдіть, щоб оформити оренду', 'Абонемент закріплює конкретне місце за вашим профілем.', button('Увійти', 'auth'));
        return;
    }
    await ctx.activity();
    state.leases = await api('/leases');
    const ordered = [...state.leases].sort((a, b) =>
        Number(['Active', 'Upcoming'].includes(b.state)) - Number(['Active', 'Upcoming'].includes(a.state)) || b.id - a.id);
    $('main').innerHTML = heading('Твоє місце на місяць', 'Фіксована ціна, обране місце та жодного автоматичного продовження.') +
        '<div id="activity">' + activeMarkup() + '</div>'+await ctx.replacementMarkup()+'<div class="section-top"><h2>Мої абонементи</h2>' +
        '<a class="btn lime" href="#home">Знайти парковку</a></div>' +
        (ordered.length ? '<div class="membership-grid">' + ordered.map(l => {
            const active = l.state === 'Active';
            const current = state.activity?.session?.leaseId === l.id;
            const command=state.activity?.accessCommand;
            const pending=l.arrivalConfirmedAt&&command?.leaseId===l.id&&command.status==='Executed'&&new Date(command.validUntil)>new Date(Date.now()+state.offset);
            const opening=command?.leaseId===l.id&&command.status==='Pending';
            return `<article class="panel membership-card"><div class="card-top">${badge(l.state)}
                <span class="small muted">${esc(l.cityName)}</span></div>
                <h3>${esc(l.zoneName)} · ${esc(l.spotNumber)}</h3>
                <p>${esc(l.plate||'Доступ профілю')}<br><span class="small muted">${calendarDate(l.startDate)} — ${calendarDate(l.endDate)} · до 00:00 дати завершення</span></p>
                <div class="membership-price">${money(l.price)} <small>₴ / місяць</small></div>
                ${l.state === 'Cancelled' ? '<p class="small">Повернення: <strong>' + money(l.refundAmount) + ' ₴</strong></p>' : ''}
                ${active && l.isBlocked ? '<p class="form-error">Місце тимчасово заблоковане: ' + esc(l.blockReason) + '. Можна звернутися до оператора або скасувати з повним поверненням.</p>' : ''}
                ${active && current ? '<p class="tag lime">Стоянка триває</p>' : ''}
                <div class="membership-actions">
                ${active&&!current&&opening?'<span class="tag">Блокіратор відкривається…</span>':active&&!current&&!pending&&l.barrierState==='Lowered'?'<span class="tag">Очікуйте закриття блокіратора</span>':active && !current ? button(pending ? 'Не заїжджатиму' : 'Відкрити місце',
                    pending ? 'membership-revoke' : 'membership-arrival', l.id, pending ? 'outline' : 'lime') : ''}
                ${['Active', 'Upcoming'].includes(l.state) ? button('Продовжити', 'membership-renew', l.id, 'light') +
                    button('Скасувати', 'membership-cancel', l.id, 'outline') : ''}
                ${state.demo&&active&&!current&&!pending&&!opening&&l.hasEntryCamera?button('Емулювати читання номера','access-lease-camera',l.id,'light'):''}${button('Квитанція', 'membership-receipt', l.id, 'light')}
                ${active ? button('Повідомити про проблему', 'journey-report', l.spotId, 'light') : ''}
                </div>
                ${active && pending && !current ? '<p class="small muted">Блокіратор відкрито · заїзд до '+ctx.date(command.validUntil)+'. Сам абонемент не скасовується при відкликанні.</p>' +
                    (state.demo ? '<details class="demo-controls"><summary>Симулятор заїзду</summary>' + button('Авто заїхало', 'demo-enter', '', 'compact') + '</details>' : '') : ''}
                </article>`;
        }).join('') + '</div>' : empty('Поки немає абонементів', 'Відкрийте парковку та виберіть «На місяць».')) +
        '<details class="panel membership-rules"><summary>Умови оренди й повернення</summary>' +
        '<p>Оренда діє від 00:00 дати початку до 00:00 відповідної дати наступного місяця, за часом Києва. Закріплюється конкретне місце профілю. Перед заїздом використовується обране у профілі авто; історія кожної стоянки зберігається окремо.</p>' +
        '<p>До початку — повне повернення. Після початку повертається вартість невикористаних повних днів; поточний день оплачується. Протягом 10 хвилин після покупки до першого заїзду — повне повернення. Якщо місце заблокував оператор — також повне.</p>' +
        '<p>Скасування припиняє дію відразу й доступне після виїзду. Стоянка після завершення абонемента оплачується похвилинно за чотирикратною ставкою, зафіксованою на заїзді. Продовження є новою покупкою за актуальною ціною. Оплати й повернення демонстраційні.</p></details>';
    if(rulesOpen && document.querySelector('.membership-rules')) document.querySelector('.membership-rules').open=true;
    if(demoOpen && document.querySelector('.demo-controls')) document.querySelector('.demo-controls').open=true;
    ctx.timers();
}

function receipt(lease) {
    const { esc, money, calendarDate, date, close, button } = ctx;
    const line = (name, value) => '<div class="summary-line"><span>' + name + '</span><strong>' + esc(value) + '</strong></div>';
    $('receipt-dialog').innerHTML = '<div class="dialog-head"><div><span class="eyebrow">RUSH · місячна оренда</span>' +
        '<h2>Квитанція абонемента</h2></div>' + close('receipt-dialog') + '</div><article class="receipt">' +
        '<p class="small muted">Навчальний документ. Реальні кошти не списуються.</p>' +
        line('Парковка', lease.cityName + ' · ' + lease.zoneName) + line('Місце / авто', lease.spotNumber + ' / ' + (lease.plate||'доступ профілю')) +
        line('Початок', calendarDate(lease.startDate)) + line('Завершення, 00:00', calendarDate(lease.endDate)) +
        line('Оплата', lease.receiptReference) + line('Квитанцію сформовано', date(lease.issuedAt)) +
        line('Сплачено', money(lease.price) + ' ₴') +
        (lease.state === 'Cancelled' ? line('Повернуто', money(lease.refundAmount) + ' ₴') +
            line('Операція повернення', lease.refundReference) + line('Причина', lease.cancelReason) : '') +
        '</article>' + button('Друкувати / зберегти PDF', 'print', '', 'light');
    $('receipt-dialog').showModal();
}

document.addEventListener('click', async event => {
    const button = event.target.closest('[data-action^="membership-"]');
    if (!button || !ctx) return;
    const id = Number(button.dataset.id);
    const lease = ctx.state.leases.find(l => l.id === id);
    if (!lease) return;
    button.disabled = true;
    try {
        const action = button.dataset.action;
        if (action === 'membership-receipt') { receipt(lease); return; }
        if (action === 'membership-renew') {
            await ctx.openZone(lease.zoneId, { mode: 'month', start: lease.endDate.slice(0, 10), spotId: lease.spotId, vehicleId: lease.vehicleId });
            return;
        }
        if (action === 'membership-arrival') {
            const p=await ctx.api('/profile');const vehicleId=p.account.defaultVehicleId||null;
            await ctx.api('/leases/'+id+'/arrival',{vehicleId});
            ctx.toast('Прибуття підтверджено. Тепер можна заїжджати.');
        }
        if (action === 'membership-revoke') {
            await ctx.api('/leases/' + id + '/arrival/revoke', {});
            ctx.toast('Намір заїхати скасовано. Абонемент продовжує діяти.');
        }
        if (action === 'membership-cancel') {
            const quote = await ctx.api('/leases/' + id + '/cancellation');
            if (!await ctx.confirm('Скасувати абонемент?',
                'Дія припиниться відразу. Демонстраційне повернення: ' + ctx.money(quote.refundAmount) + ' ₴. Історія та квитанції збережуться.',
                'Скасувати й повернути')) return;
            const result = await ctx.api('/leases/' + id + '/cancel', { expectedRefund: quote.refundAmount });
            ctx.toast('Скасовано. Повернення ' + ctx.money(result.refundAmount) + ' ₴.');
        }
        await renderMemberships(ctx);
    } catch (error) { ctx.toast(error.message, true); }
    finally { button.disabled = false; }
});
