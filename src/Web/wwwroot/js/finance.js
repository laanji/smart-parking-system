import {serviceIdentityMarkup} from './hardening.js?v=20261210-consistency3';
import {readinessMarkup,barrierPanel,renderBarrierRows} from './access.js?v=20261210-consistency3';
let ctx;
const $=id=>document.getElementById(id);
export function localInput(value=new Date()) {
    const p=Object.fromEntries(new Intl.DateTimeFormat('sv-SE',{timeZone:'Europe/Kyiv',year:'numeric',month:'2-digit',day:'2-digit',hour:'2-digit',minute:'2-digit',hourCycle:'h23'}).formatToParts(new Date(value)).map(x=>[x.type,x.value]));
    return `${p.year}-${p.month}-${p.day}T${p.hour}:${p.minute}`;
}
export function toUtc(value) {
    if(!/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}$/.test(value))throw Error('Вкажіть дату й час.');
    const target=Date.parse(value+'Z');let guess=target;
    for(let i=0;i<3;i++)guess+=target-Date.parse(localInput(guess)+'Z');
    if(localInput(guess)!==value)throw Error('Цей місцевий час не існує через переведення годинника. Оберіть інший.');
    return new Date(guess).toISOString();
}
export async function replacementMarkup(context) {
    ctx=context;const data=await ctx.api('/service');const offers=data.replacements.filter(r=>r.status==='Offered'&&(!r.offerExpiresAt||new Date(r.offerExpiresAt)>new Date()));
    return offers.length?'<section class="panel"><h2>Пропозиції заміни місця</h2>'+offers.map(r=>'<div class="support-item"><strong>'+ctx.esc(r.zoneName+' · '+r.oldNumber+' → '+(r.newZoneName||r.zoneName)+' · '+r.newNumber)+'</strong><p>'+ctx.esc(r.reason)+'</p><p class="small">'+(r.offeredRate!=null?ctx.money(r.offeredRate)+' ₴/год · ':'')+(r.distanceMeters?Math.round(r.distanceMeters)+' м по прямій':'На цій парковці')+'</p>'+(r.newAddress?'<p>'+ctx.esc(r.newAddress)+' · <a class="text-link" href="'+ctx.mapLink(r.latitude,r.longitude)+'" target="_blank" rel="noopener">Маршрут ↗</a></p>':'')+'<p class="small muted">Строк зберігається; ціна не вища за початкову. Доступність перевіряється повторно.</p>'+ctx.button('Прийняти','finance-accept',r.id,'lime')+' '+ctx.button('Відхилити','finance-decline',r.id,'light')+'</div>').join('')+'</section>':'';
}
export async function financeBadge(context) {
    ctx=context;
    if(!context.state.user)return;
    try{const list=await context.api('/notifications');const el=$('notification-count');if(el)el.textContent=String(list.filter(n=>!n.readAt).length);}catch{}
}
export async function renderFinance(route,context) {
    ctx=context;if(!ctx.state.user){ctx.openAuth();return;}
    if(route==='service'){if(!ctx.state.user.roles.some(r=>['Operator','Administrator'].includes(r)))throw Error('Розділ доступний службовим користувачам.');return renderService();}
    if(route==='notifications') {
        const list=await ctx.api('/notifications');
        $('main').innerHTML=ctx.heading('Сповіщення','Бронювання, баланс та відповіді сервісу.')+'<section class="panel">'+ctx.button('Позначити все прочитаним','finance-read','','light')+
            (list.length?list.map(n=>'<article class="support-item '+(!n.readAt?'unread':'')+'"><p>'+ctx.esc(n.message)+'</p><span class="small muted">'+ctx.date(n.createdAt)+'</span> <a class="text-link" href="'+ctx.esc(n.link)+'">Відкрити →</a>'+(!n.readAt?' '+ctx.button('Прочитано','finance-read',n.id,'compact light'):'')+'</article>').join(''):'<p>Поки немає сповіщень.</p>')+'</section>';return;
    }
    const w=await ctx.api('/wallet');
    const kinds={TopUp:'Демо-поповнення',SessionDebit:'Оплата стоянки',LeaseDebit:'Купівля абонемента',LeaseRefund:'Повернення за абонемент',NoShowDebit:'Штраф за неявку',NoShowRefund:'Повернення штрафу',SessionRefund:'Повернення за стоянку'};
    $('main').innerHTML=ctx.heading('Твій баланс','Перевірена тестова картка, гарантійні кошти та розрахунки.')+await readinessMarkup(ctx,true)+
        '<div class="wallet-totals"><section class="panel"><span class="small muted">Доступно</span><h2>'+ctx.money(w.available)+' ₴</h2></section><section class="panel"><span class="small muted">Гарантійні резерви</span><h2>'+ctx.money(w.held)+' ₴</h2></section><section class="panel"><span class="small muted">Борг</span><h2>'+ctx.money(w.debt)+' ₴</h2></section></div>'+
        '<div class="two-columns"><section class="panel"><h2>Поповнити демо-баланс</h2><form id="wallet-top-up" data-key="'+crypto.randomUUID()+'"><label>Сума, ₴<input name="amount" type="number" min="1" max="10000" step="0.01" value="500" required></label><p class="small muted">Реальні гроші не списуються. Одна операція зараховується один раз.</p><p class="form-error" role="alert"></p><button class="btn lime" type="submit">Поповнити</button></form></section><section class="panel"><h2>Як працює резерв</h2><p>Під бронювання блокується вартість чотирьох годин. Це ваші кошти, які тимчасово недоступні для інших замовлень.</p><p>Після виїзду списується фактична вартість, решта розблоковується. При тривалій стоянці забезпечення збільшується за наявності коштів.</p>'+(w.debt>0?ctx.button('Погасити борг з балансу','finance-debt','','lime'):'')+'</section></div>'+
        '<section class="panel"><h2>Активні гарантійні резерви</h2>'+(w.holds.length?w.holds.map(h=>'<div class="summary-line"><span>'+(h.sessionId?'Стоянка №'+h.sessionId:'Бронювання №'+h.bookingId)+'</span><strong>'+ctx.money(h.amount)+' ₴</strong></div>').join(''):'<p class="muted">Немає заблокованих коштів.</p>')+'</section>'+
        '<section class="panel"><h2>Історія балансу</h2>'+(w.entries.length?'<div class="table-wrap"><table><thead><tr><th>Дата</th><th>Операція</th><th>Сума</th></tr></thead><tbody>'+w.entries.map(e=>'<tr><td>'+ctx.date(e.createdAt)+'</td><td>'+ctx.esc(kinds[e.kind])+'</td><td class="nowrap">'+(e.amount>0?'+':'')+ctx.money(e.amount)+' ₴</td></tr>').join('')+'</tbody></table></div>':'<p class="muted">Поповніть баланс перед першим бронюванням.</p>')+'</section>'+
        (w.fees.length?'<section class="panel"><h2>Нарахування за неявку</h2>'+w.fees.map(f=>'<div class="summary-line"><span>Бронювання '+ctx.esc(f.reference)+' · '+ctx.date(f.createdAt)+'</span><strong>'+ctx.money(f.amount)+' ₴</strong></div>'+(f.refundId?'<p class="small muted">Скасовано. Повернено '+ctx.money(f.refundedAmount)+' ₴. '+ctx.esc(f.refundReason)+'</p>':ctx.button('Оскаржити / листування','completion-appeal',f.id,'compact light'))).join('')+'</section>':'');
}
async function renderService() {
    const [data,leases,zones]=await Promise.all([ctx.api('/operator/service'),ctx.api('/operator/leases'),ctx.api('/zones')]);ctx.state.services={data,leases,zones};
    const activeLeases=leases.filter(l=>['Active','Upcoming'].includes(l.state));
    $('main').innerHTML=ctx.heading('Сервісні ситуації','Заміни місць, перевірка стоянок і планові роботи.')+await serviceIdentityMarkup(ctx,data)+await barrierPanel(ctx)+
        '<section class="panel"><h2>Запропонувати заміну</h2><form id="replacement-offer"><label>Замовлення<select name="order" id="replacement-order" required><option value="">Оберіть замовлення</option>'+data.bookings.map(b=>'<option value="b:'+b.id+'">Бронь '+ctx.esc(b.reference+' · '+b.zoneName+' · '+b.spotNumber)+'</option>').join('')+activeLeases.map(l=>'<option value="l:'+l.id+'">Абонемент №'+l.id+' · '+ctx.esc(l.zoneName+' · '+l.spotNumber)+'</option>').join('')+'</select></label><label>Рівноцінне місце<select name="spot" id="replacement-target" required><option value="">Спочатку оберіть замовлення</option></select></label><label>Причина<input name="reason" minlength="5" maxlength="300" required></label><p class="small muted">Для бронювання: той самий тип місця, до 2 км у цьому місті. Для абонемента — та сама парковка. Клієнт сам приймає пропозицію; доступність перевіряється повторно.</p><p class="form-error"></p><button class="btn lime" type="submit">Надіслати пропозицію</button></form></section>'+
        '<section class="panel"><h2>Стоянки на перевірці</h2>'+(data.reviews.length?data.reviews.map(s=>'<div class="support-item"><strong>'+ctx.esc(s.zoneName+' · '+s.spotNumber)+'</strong><p>'+ctx.esc(s.driverName||'Невстановлений водій')+' · з '+ctx.date(s.entryAt)+'</p><p>'+ctx.esc(s.reviewReason)+'</p>'+ctx.button('Уточнити виїзд','finance-review',s.id,'light')+'</div>').join(''):'<p class="muted">Немає спірних стоянок.</p>')+'</section>'+
        (ctx.state.user.roles.includes('Administrator')?'<section class="panel"><h2>Запланувати роботи</h2><form id="maintenance-create"><label>Парковка<select name="zone" required>'+zones.map(z=>'<option value="'+z.id+'">'+ctx.esc(z.cityName+' · '+z.name)+'</option>').join('')+'</select></label><div class="two-columns"><label>Початок, час Києва<input name="start" type="datetime-local" required value="'+localInput()+'"></label><label>Завершення, час Києва<input name="end" type="datetime-local" required></label></div><label>Причина<input name="reason" minlength="5" maxlength="300" required></label><p class="small muted">Перед створенням покажемо зачеплені замовлення. Броні скасуються без штрафу, абонементам буде доступне повне повернення.</p><p class="form-error"></p><button class="btn lime" type="submit">Перевірити наслідки</button></form></section>':'')+
        '<section class="panel"><h2>Календар робіт</h2>'+(data.maintenance.length?data.maintenance.map(m=>'<div class="support-item"><strong>'+ctx.esc(m.zoneName)+'</strong><p>'+ctx.date(m.startsAt)+' — '+ctx.date(m.endsAt)+'</p><p>'+ctx.esc(m.reason)+'</p>'+(m.cancelledAt?'<span class="tag">Скасовано</span>':new Date(m.endsAt)<new Date()?'<span class="tag">Завершено</span>':ctx.state.user.roles.includes('Administrator')?ctx.button('Скасувати роботи','finance-maintenance-cancel',m.id,'light'):'')+'</div>').join(''):'<p class="muted">Поки роботи не заплановані.</p>')+'</section>';
    renderBarrierRows();
}
document.addEventListener('change',async event=>{
    if(event.target.id!=='replacement-order'||!ctx)return;
    try{const [kind,id]=event.target.value.split(':');const data=ctx.state.services;const order=(kind==='b'?data.data.bookings:data.leases).find(o=>o.id===Number(id));if(!order)return;
        const zone=await ctx.api('/zones/'+order.zoneId);const original=zone.spots.find(s=>s.id===order.spotId);
        $('replacement-target').innerHTML=zone.spots.filter(s=>s.id!==order.spotId&&s.typeCode===original.typeCode&&!['Blocked','Unknown'].includes(s.status)).map(s=>'<option value="'+s.id+'">'+ctx.esc(s.number+' · '+ctx.labels[s.status])+'</option>').join('');
    }catch(error){ctx.toast(error.message,true);}
});
document.addEventListener('submit',async event=>{
    const form=event.target;if(!['wallet-top-up','replacement-offer','maintenance-create','session-review-form'].includes(form.id)||!ctx)return;
    event.preventDefault();const submit=form.querySelector('[type="submit"]');submit.disabled=true;
    try{const v=Object.fromEntries(new FormData(form));
        if(form.id==='wallet-top-up') {if(form.dataset.amount&&form.dataset.amount!==v.amount)form.dataset.key=crypto.randomUUID();form.dataset.amount=v.amount;await ctx.api('/wallet/top-up',{amount:Number(v.amount),requestId:form.dataset.key});ctx.toast('Демонстраційний баланс поповнено.');await renderFinance('wallet',ctx);}
        if(form.id==='replacement-offer'){const [kind,id]=v.order.split(':');await ctx.api('/operator/replacements',{bookingId:kind==='b'?Number(id):null,leaseId:kind==='l'?Number(id):null,newSpotId:Number(v.spot),reason:v.reason});await renderService();ctx.toast('Пропозицію надіслано клієнту.');}
        if(form.id==='maintenance-create'){const body={zoneId:Number(v.zone),startsAt:toUtc(v.start),endsAt:toUtc(v.end),reason:v.reason};const impact=await ctx.api('/admin/maintenance/impact?'+new URLSearchParams(body));if(!await ctx.confirm('Запланувати роботи?',`Зачеплено замовлень і поточних стоянок: ${impact.length}. ${impact.slice(0,10).map(o=>o.kind+' №'+o.id+' ('+o.driverName+')').join('; ')}${impact.length>10?' та інші':''}. Броні буде скасовано без штрафу; відкриті стоянки залишаться. Власники абонементів отримають сповіщення та право повного повернення.`, 'Створити'))return;await ctx.api('/admin/maintenance',body);await renderService();}
        if(form.id==='session-review-form'){await ctx.api('/operator/sessions/'+form.dataset.id+'/review',{exitAt:toUtc(v.exit),reason:v.reason});$('journey-dialog').close();await renderService();}
    }catch(error){form.querySelector('.form-error').textContent=error.message;}finally{submit.disabled=false;}
});
document.addEventListener('click',async event=>{
    const b=event.target.closest('[data-action^="finance-"]');if(!b||!ctx)return;const id=Number(b.dataset.id);b.disabled=true;
    try{const a=b.dataset.action;
        if(a==='finance-default'){await ctx.api('/vehicles/'+id+'/default',{});await ctx.route();ctx.toast('Авто за замовчуванням змінено. Поточні поїздки не переписуються.');}
        if(a==='finance-debt'){await ctx.api('/wallet/pay-debt',{});await renderFinance('wallet',ctx);}
        if(a==='finance-read'){await ctx.api('/notifications/read',{id:id||null});await renderFinance('notifications',ctx);await financeBadge(ctx);}
        if(a==='finance-accept'||a==='finance-decline'){await ctx.api('/replacements/'+id+'/respond',{accept:a==='finance-accept'});await ctx.route();}
        if(a==='finance-maintenance-cancel'){if(await ctx.confirm('Скасувати роботи?','Доступність відновиться за фактичним станом. Попередні скасовані бронювання не відновлюються автоматично.')){await ctx.api('/admin/maintenance/'+id+'/cancel',{});await renderService();}}
        if(a==='finance-review'){const dialog=$('journey-dialog');dialog.innerHTML='<div class="dialog-head"><h2>Уточнити фактичний виїзд</h2>'+ctx.close('journey-dialog')+'</div><form id="session-review-form" data-id="'+id+'"><label>Виїзд, час Києва<input name="exit" type="datetime-local" value="'+localInput()+'" required></label><label>Обґрунтування<input name="reason" minlength="5" maxlength="300" required></label><p class="small muted">Після підтвердження розрахується фактична вартість і відбудеться оплата з балансу. Фізичний стан місця визначається окремо.</p><p class="form-error"></p><button class="btn lime" type="submit">Підтвердити виїзд</button></form>';dialog.showModal();}
    }catch(error){ctx.toast(error.message,true);}finally{b.disabled=false;}
});
