import {localInput,toUtc} from './finance.js?v=20261210-consistency3';
let ctx;
const openingKeys=new Map();
const $=id=>document.getElementById(id);
export function bindAccess(context){ctx=context;}

export async function readinessMarkup(context,withCard=true){
    ctx=context;
    const r=await ctx.api('/account/readiness');
    return `<section class="panel access-readiness"><div class="card-top"><h2>${withCard?'Спосіб оплати':'Підтвердження контакту'}</h2><span class="tag ${r.ready?'lime':''}">${r.ready?'Готово до паркування':'Потрібне налаштування'}</span></div>
    <p>${ctx.esc(r.email)} · ${r.emailVerified?'пошту підтверджено':'пошта не підтверджена'}</p>
    ${!r.emailVerified?'<p class="small muted">На локальному стенді лист доставляється в демо-пошту цього профілю.</p>'+ctx.button('Надіслати лист','access-send','','lime')+' '+ctx.button('Відкрити демо-лист','access-mail','','light'):''}
    ${withCard?(r.methods.length?r.methods.map(m=>'<div class="summary-line"><strong>'+ctx.esc(m.brand)+' ···· '+ctx.esc(m.last4)+'</strong>'+ctx.button('Відв’язати','access-remove',m.id,'compact light')+'</div><p class="small muted">Перевірку пройдено: тестове списання 1 ₴ та повернення 1 ₴. Реальні гроші не рухаються.</p>').join(''):
    '<p>Перед бронюванням потрібна перевірена тестова картка.</p><form id="access-card-form" data-key="'+crypto.randomUUID()+'"><label>Сценарій тестового провайдера<select name="scenario"><option value="Success">Visa ···· 4242 — успішна перевірка</option><option value="Declined">Картку відхилено</option></select></label><p class="small muted">Справжній номер картки та CVV не вводяться. Провайдер емулює перевірку й повернення 1 ₴; сума не зараховується на баланс.</p><p class="form-error" role="alert"></p><button class="btn lime" type="submit" '+(!r.emailVerified?'disabled':'')+'>Перевірити й прив’язати</button></form>'):
    '<a class="text-link" href="#wallet">Картка та гарантійні кошти →</a>'}
    ${withCard&&r.checks.length?'<details><summary>Історія перевірок</summary>'+r.checks.map(c=>'<p class="small">'+ctx.date(c.createdAt)+' · '+(c.scenario==='Success'?'успішно: −1 ₴ / +1 ₴':'відхилено: 0 ₴')+'</p>').join('')+'</details>':''}</section>`;
}

export async function barrierPanel(context){
    ctx=context;const data=await ctx.api('/operator/barriers');ctx.state.barrierData=data;
    const zones=[...new Map(data.barriers.map(b=>[b.zoneId,b.zoneName])).entries()];ctx.state.barrierZone??=zones[0]?.[0];
    return '<section class="panel"><h2>Індивідуальні блокіратори</h2><p class="small muted">Підняття дозволено лише за свіжого підтвердження відсутності автомобіля. Команда й відповідь пристрою зберігаються окремо.</p><label>Парковка<select id="access-equipment-filter">'+zones.map(([id,name])=>'<option value="'+id+'" '+(Number(ctx.state.barrierZone)===id?'selected':'')+'>'+ctx.esc(name)+'</option>').join('')+'</select></label><div id="access-equipment-list"></div></section>';
}
export function renderBarrierRows(){
    if(!$('access-equipment-filter'))return;
    const names={Raised:'Піднятий · місце захищене',Lowered:'Опущений',Unknown:'Стан невідомий',Fault:'Несправність'};
    $('access-equipment-list').innerHTML=ctx.state.barrierData.barriers.filter(b=>b.zoneId===Number($('access-equipment-filter').value)).map(b=>'<div class="support-item"><div class="summary-line"><strong>'+ctx.esc(b.spotNumber+' · '+b.serialNumber)+'</strong><span class="tag">'+ctx.esc(names[b.state])+'</span></div><p class="small muted">Останній зв’язок: '+ctx.date(b.lastSeenAt)+'</p><details><summary>Діагностика зв’язку</summary><p class="small">Сеанс: '+ctx.esc(b.deviceSessionId||'постійний лічильник до першого перезапуску')+'</p><p class="small">Послідовність: '+ctx.esc(b.lastSequence)+'</p></details>'+(b.isSimulated?ctx.button('Емулювати збій','access-fault',b.id,'compact light')+' '+ctx.button('Відновити','access-restore',b.id,'compact light'):'')+'</div>').join('');
}

document.addEventListener('change',e=>{if(e.target.id==='access-equipment-filter'){ctx.state.barrierZone=Number(e.target.value);renderBarrierRows();}});
document.addEventListener('submit',async e=>{
    if(!ctx||!['access-card-form','access-extension-form'].includes(e.target.id))return;
    e.preventDefault();const f=e.target,b=f.querySelector('[type="submit"]');b.disabled=true;
    try{
        if(f.id==='access-card-form'){
            const result=await ctx.api('/account/payment-methods/demo',{scenario:f.elements.scenario.value,requestId:f.dataset.key});
            if(!result.verified){f.dataset.key=crypto.randomUUID();throw Error('Тестовий провайдер відхилив картку. Оплата не дозволена.');}
            ctx.toast('Тестову картку перевірено й прив’язано.');await ctx.route();
        }else{
            await ctx.api('/sessions/'+f.dataset.id+'/extend',{endsAt:toUtc(f.elements.end.value),expectedEndAt:f.dataset.old,requestId:f.dataset.key});
            $('journey-dialog').close();ctx.toast('Новий час завершення погоджено.');await ctx.route();
        }
    }catch(error){f.querySelector('.form-error').textContent=error.message;}finally{b.disabled=false;}
});

document.addEventListener('click',async e=>{
    const b=e.target.closest('[data-action^="access-"]');if(!b||!ctx)return;
    b.disabled=true;const id=Number(b.dataset.id),action=b.dataset.action;
    try{
        if(action==='access-send'){await ctx.api('/account/verification/send',{});ctx.toast('Лист створено. Натисніть «Відкрити демо-лист».');}
        if(action==='access-mail'){
            const letter=await ctx.api('/account/verification/message');
            if(await ctx.confirm('Демо-лист RUSH','Підтвердити електронну адресу цього профілю? У справжньому сервісі посилання надійде на пошту. На локальному стенді доставку емульовано.','Підтвердити пошту')){
                await ctx.api('/account/verification/confirm',{token:letter.token});ctx.toast('Пошту підтверджено.');await ctx.route();
            }
        }
        if(action==='access-remove'){if(await ctx.confirm('Відв’язати тестову картку?','Нове бронювання потребуватиме повторної перевірки способу оплати.')){await ctx.api('/account/payment-methods/'+id+'/remove',{});await ctx.route();}}
        if(action==='access-open'){
            const old=ctx.state.activity?.accessCommand;
            if(old?.bookingId===id&&old.status!=='Pending')openingKeys.delete(id);
            if(!openingKeys.has(id))openingKeys.set(id,crypto.randomUUID());
            const result=await ctx.api('/bookings/'+id+'/open',{requestId:openingKeys.get(id)});
            if(['Failed','TimedOut'].includes(result.status)){openingKeys.delete(id);throw Error('Попередній доступ не підтверджено. Повторіть відкриття.');}
            ctx.toast('Команду надіслано. Дочекайтеся підтвердження відкриття.');await ctx.route();
        }
        if(action==='access-camera'||action==='access-lease-camera'){const order=action==='access-camera'?ctx.state.activity.booking:ctx.state.leases?.find(l=>l.id===id);if(!(order?.cameraPlate||order?.plate))throw Error('Оберіть автомобіль у профілі перед зчитуванням номера.');const result=await ctx.api('/demo/camera',{eventId:crypto.randomUUID(),zoneId:order.zoneId,plate:order.cameraPlate||order.plate});if(!result.accepted)throw Error(result.reason);ctx.toast('Номер звірено. Очікуємо відкриття блокіратора.');await ctx.route();}
        if(action==='access-history'){
            const items=await ctx.api('/bookings/'+id+'/changes');const d=$('journey-dialog');
            d.innerHTML='<div class="dialog-head"><h2>Історія умов бронювання</h2>'+ctx.close('journey-dialog')+'</div>'+items.map(h=>'<article class="support-item"><strong>'+(h.changeKind==='Extend'?'Продовжено стоянку':'Перенесено бронювання')+'</strong><p>'+ctx.date(h.createdAt)+' · '+ctx.esc(h.actorName)+'</p><p>Прибуття: '+ctx.date(h.oldScheduledAt)+' → '+ctx.date(h.newScheduledAt)+'</p><p>Завершення: '+(h.oldEndsAt?ctx.date(h.oldEndsAt):'не зафіксовано для попередніх умов')+' → '+(h.newEndsAt?ctx.date(h.newEndsAt):'не зафіксовано')+'</p><p>Тариф: '+ctx.money(h.oldRate)+' → '+ctx.money(h.newRate)+' ₴/год</p></article>').join('');d.showModal();
        }
        if(action==='access-extend'){
            const s=ctx.state.activity.session,dialog=$('journey-dialog');
            dialog.innerHTML='<div class="dialog-head"><h2>Продовжити стоянку</h2>'+ctx.close('journey-dialog')+'</div><form id="access-extension-form" data-id="'+s.id+'" data-key="'+crypto.randomUUID()+'" data-old="'+ctx.esc(s.plannedEndAt)+'"><p>Погоджене завершення: '+ctx.date(s.plannedEndAt)+'. Ставка '+ctx.money(s.hourlyRate)+' ₴/год зберігається. Продовження можливе до початку перевищення, якщо інтервал вільний.</p><label>Нове завершення, час Києва<input name="end" type="datetime-local" value="'+localInput(new Date(s.plannedEndAt).getTime()+3600000)+'" required></label><p class="form-error" role="alert"></p><button class="btn lime" type="submit">Погодити новий час</button></form>';dialog.showModal();
        }
        if(action==='access-fault'||action==='access-restore'){
            const reason=await ctx.ask('Причина сервісної дії','Вкажіть причину (5–300 символів).');
            if(reason){await ctx.api('/operator/barriers/'+id+'/state',{state:action==='access-fault'?'Fault':'Raised',reason});await ctx.route();}
        }
    }catch(error){ctx.toast(error.message,true);}finally{b.disabled=false;}
});
