import {localInput,toUtc} from './finance.js?v=20261210-consistency3';
let ctx;
const $=id=>document.getElementById(id);
const states={Open:'Відкрите',InProgress:'У роботі',AwaitingApproval:'Очікує погодження',Closed:'Закрите'};
const staff=()=>ctx.state.user?.roles.some(r=>['Operator','Administrator'].includes(r));
export function bindCompletion(context){ctx=context;}
function form(title,fields,label,handler){
    const d=$('journey-dialog');
    d.innerHTML='<div class="dialog-head"><h2>'+ctx.esc(title)+'</h2>'+ctx.close('journey-dialog')+'</div><form id="completion-form">'+fields+'<p class="form-error" role="alert"></p><button class="btn lime" type="submit">'+ctx.esc(label)+'</button></form>';
    if(!d.open)d.showModal();
    $('completion-form').onsubmit=async e=>{e.preventDefault();const f=e.target,b=f.querySelector('[type="submit"]');b.disabled=true;try{await handler(Object.fromEntries(new FormData(f)),f,d);}catch(error){f.querySelector('.form-error').textContent=error.message;}finally{b.disabled=false;}};
}
let ticketFilters={q:'',status:'',kind:'',page:1},ticketOwner=null,ticketAll=false,ticketLoad=0;
export async function ticketMarkup(context,all=false){
    ctx=context;
    if(ticketOwner!==ctx.state.user?.id||ticketAll!==all){ticketFilters={q:'',status:'',kind:'',page:1};ticketOwner=ctx.state.user?.id;ticketAll=all;}
    const query=new URLSearchParams(ticketFilters),data=await ctx.api((all?'/operator/tickets/search':'/tickets/search')+'?'+query);ticketFilters.page=data.page;
    return '<section id="tickets-panel" class="panel"><h2>'+(all?'Звернення клієнтів':'Листування з підтримкою')+'</h2>'+(all?'':ctx.button('Нове звернення','completion-new','','light'))+
        '<form id="ticket-search" class="ticket-filters"><label>Пошук<input name="q" maxlength="100" value="'+ctx.esc(ticketFilters.q)+'" placeholder="Тема, номер звернення або код броні'+(all?', ім’я клієнта':'')+'"></label><label>Стан<select name="status"><option value="">Усі стани</option><option value="Active" '+(ticketFilters.status==='Active'?'selected':'')+'>Усі незакриті</option>'+Object.entries(states).map(([s,l])=>'<option value="'+s+'" '+(ticketFilters.status===s?'selected':'')+'>'+l+'</option>').join('')+'</select></label><label>Тип<select name="kind"><option value="">Усі звернення</option><option value="General" '+(ticketFilters.kind==='General'?'selected':'')+'>Загальні</option><option value="FineAppeal" '+(ticketFilters.kind==='FineAppeal'?'selected':'')+'>Оскарження штрафів</option></select></label><button class="btn light" type="submit">Знайти</button></form>'+
        '<p class="small muted ticket-results-count" role="status">Звернень: '+data.total+'</p>'+
        (data.items.length?data.items.map(t=>'<article class="support-item"><strong>'+ctx.esc(t.subject)+'</strong><p class="small muted">№'+t.id+' · '+ctx.date(t.updatedAt)+' · '+states[t.status]+(all?' · '+ctx.esc(t.ownerName):'')+'</p>'+(t.feeId?'<p>Штраф '+ctx.money(t.feeAmount)+' ₴ · бронь '+ctx.esc(t.bookingReference)+(t.refundId?' · скасовано, повернено '+ctx.money(t.refundedAmount)+' ₴':'')+'</p>':'')+ctx.button('Відкрити листування','completion-ticket',t.id,'compact light')+'</article>').join(''):'<p class="muted">Звернень за цими фільтрами немає.</p>')+
        '<div class="table-pagination"><span>Сторінка '+data.page+' із '+Math.max(1,Math.ceil(data.total/data.pageSize))+'</span><div>'+(data.page>1?ctx.button('Назад','completion-ticket-page',-1,'compact light'):'')+' '+(data.page*data.pageSize<data.total?ctx.button('Далі','completion-ticket-page',1,'compact light'):'')+' '+(ticketFilters.q||ticketFilters.status||ticketFilters.kind?ctx.button('Скинути фільтри','completion-ticket-reset','','compact light'):'')+'</div></div></section>';
}
export function supportHasDraft(){
    const f=document.getElementById('ticket-search');if(!f)return false;
    return f.contains(document.activeElement)||['q','status','kind'].some(key=>f.elements[key].value!==String(ticketFilters[key]));
}
export async function refreshTicketPanel(){
    const version=++ticketLoad;const html=await ticketMarkup(ctx,ticketAll);if(version===ticketLoad&&document.getElementById('tickets-panel'))document.getElementById('tickets-panel').outerHTML=html;
}
document.addEventListener('submit',async e=>{
    if(e.target.id!=='ticket-search'||!ctx)return;e.preventDefault();
    const f=e.target,b=f.querySelector('[type="submit"]');b.disabled=true;
    try{ticketFilters={...Object.fromEntries(new FormData(f)),page:1};await refreshTicketPanel();}catch(error){ctx.toast(error.message,true);}finally{b.disabled=false;}
});

async function openThread(id){
    const {ticket:t,messages}=await ctx.api('/tickets/'+id);const d=$('journey-dialog');
    d.innerHTML='<div class="dialog-head"><div><h2>'+ctx.esc(t.subject)+'</h2><p>№'+t.id+' · '+states[t.status]+'</p></div>'+ctx.close('journey-dialog')+'</div>'+
        (t.feeId?'<div class="callout">Штраф '+ctx.money(t.feeAmount)+' ₴ · бронювання '+ctx.esc(t.bookingReference)+(t.refundId?'<p>Штраф скасовано. Повернено '+ctx.money(t.refundedAmount)+' ₴. '+ctx.esc(t.refundReason)+'</p>':'<p class="small">Саме звернення не скасовує штраф. Після погодження повертається сплачена сума, несплачений залишок анулюється.</p>')+'</div>':'')+
        '<div class="ticket-messages">'+messages.map(m=>'<article class="support-item '+(m.isStaff?'support-reply':'')+'"><strong>'+ctx.esc(m.authorName)+(m.isStaff?' · підтримка':'')+'</strong><p class="message-body">'+ctx.esc(m.body)+'</p><span class="small muted">'+ctx.date(m.createdAt)+'</span></article>').join('')+'</div>'+
        '<form id="ticket-reply"><label>Повідомлення<textarea name="message" rows="3" minlength="3" maxlength="2000" required></textarea></label>'+
        (staff()&&!t.refundId?'<label>Стан<select name="status">'+Object.entries(states).filter(([s])=>s!=='AwaitingApproval'||t.feeId).map(([s,l])=>'<option value="'+s+'" '+(s===t.status?'selected':'')+'>'+l+'</option>').join('')+'</select></label>':'')+
        '<p class="form-error" role="alert"></p><button class="btn lime" type="submit">Надіслати</button></form>'+
        (ctx.state.user.roles.includes('Administrator')&&t.status==='AwaitingApproval'&&!t.refundId?'<hr><form id="ticket-refund"><h3>Погодити скасування штрафу</h3><label>Обґрунтування<textarea name="reason" minlength="5" maxlength="500" required></textarea></label><p class="small muted">Буде повернено лише фактично сплачені кошти. Повторне погодження не зарахує їх вдруге.</p><p class="form-error" role="alert"></p><button type="submit" class="btn lime">Підтвердити повернення</button></form>':'');
    if(!d.open)d.showModal();
    for(const kind of ['reply','refund']){const f=$('ticket-'+kind);if(!f)continue;f.onsubmit=async e=>{e.preventDefault();const b=f.querySelector('button');b.disabled=true;try{const v=Object.fromEntries(new FormData(f));if(kind==='refund'&&!await ctx.confirm('Скасувати штраф?','Сплачені кошти повернуться на баланс, а несплачений залишок буде анульовано. Причина та рішення збережуться.','Погодити'))return;await ctx.api((kind==='reply'?'/tickets/':'/admin/tickets/')+id+'/'+kind,v);await openThread(id);await ctx.route();}catch(error){f.querySelector('.form-error').textContent=error.message;}finally{b.disabled=false;}};}
}
export function openReset(token){
    history.replaceState(null,'',location.pathname+location.search+'#home');
    form('Новий пароль','<p class="small muted">Одноразове посилання діє одну годину. Після зміни потрібно увійти знову.</p><label>Новий пароль<input name="password" type="password" autocomplete="new-password" minlength="8" maxlength="128" required></label><label>Повторіть пароль<input name="repeat" type="password" autocomplete="new-password" minlength="8" maxlength="128" required></label>','Зберегти пароль',async(v,f,d)=>{if(v.password!==v.repeat)throw Error('Паролі не збігаються.');await ctx.api('/auth/password/reset',{token,newPassword:v.password});d.close();location.reload();});
}
document.addEventListener('click',async e=>{
    const b=e.target.closest('[data-action^="completion-"]');if(!b||!ctx)return;b.disabled=true;
    try{const a=b.dataset.action,id=Number(b.dataset.id);
        if(a==='completion-ticket-page'){ticketFilters.page+=id;await refreshTicketPanel();return;}
        if(a==='completion-ticket-reset'){ticketFilters={q:'',status:'',kind:'',page:1};await refreshTicketPanel();return;}
        if(a==='completion-ticket'){await openThread(id);return;}
        if(a==='completion-new'||a==='completion-appeal'){
            form(a==='completion-appeal'?'Оскаржити штраф':'Звернутися до підтримки',(a==='completion-appeal'?'<p class="small muted">Поясніть обставини неявки. Підтримка перевірить ситуацію; повернення погоджує адміністратор.</p>':'<label>Тема<input name="subject" minlength="3" maxlength="150" required></label>')+'<label>Повідомлення<textarea name="message" rows="4" minlength="3" maxlength="2000" required></textarea></label>','Надіслати',async(v,f,d)=>{const r=await ctx.api('/tickets',{subject:v.subject||'Оскарження штрафу за неявку',message:v.message,feeId:a==='completion-appeal'?id:null});await openThread(r.id);});return;
        }
        if(a==='completion-password'){
            form('Змінити пароль','<label>Поточний пароль<input name="current" type="password" autocomplete="current-password" maxlength="128" required></label><label>Новий пароль<input name="password" type="password" autocomplete="new-password" minlength="8" maxlength="128" required></label><label>Повторіть новий пароль<input name="repeat" type="password" autocomplete="new-password" minlength="8" maxlength="128" required></label><p class="small muted">Від 8 символів, літера та цифра. Усі попередні входи буде завершено.</p>','Змінити',async(v,f,d)=>{if(v.password!==v.repeat)throw Error('Паролі не збігаються.');await ctx.api('/auth/password/change',{currentPassword:v.current,newPassword:v.password});d.close();location.reload();});return;
        }
        if(a==='completion-forgot'){
            $('auth-dialog').close();form('Відновити доступ','<label>Електронна пошта<input name="email" type="email" autocomplete="email" maxlength="254" required></label><p class="small muted">Навчальна локальна доставка: лист з посиланням з’явиться у папці проєкту .local/mail. Справжній email не надсилається.</p>','Створити лист',async(v,f,d)=>{const r=await ctx.api('/auth/password/forgot',v);f.innerHTML='<p role="status">'+ctx.esc(r.message)+'</p>';});return;
        }
        if(a==='completion-reschedule'){
            let quote=null,request=crypto.randomUUID(),payload=null;
            form('Перенести бронювання','<label>Нове прибуття, час Києва<input name="arrival" type="datetime-local" min="'+localInput()+'" required></label><div id="reschedule-terms"><p class="small muted">Спочатку перевіримо доступність і нові умови. Номер броні, місце й автомобіль збережуться.</p></div>','Перевірити умови',async(v,f,d)=>{
                const arrivalAt=toUtc(v.arrival);
                if(!quote||payload!==arrivalAt){quote=await ctx.api('/bookings/'+id+'/reschedule/quote?arrivalAt='+encodeURIComponent(arrivalAt));payload=arrivalAt;request=crypto.randomUUID();$('reschedule-terms').innerHTML='<div class="callout"><p>'+ctx.date(quote.oldArrivalAt)+' → '+ctx.date(quote.arrivalAt)+'</p><p>Завершення: '+ctx.date(quote.endsAt)+'. Після нього — похвилинний тариф ×4.</p><p>Тариф: '+ctx.money(quote.hourlyRate)+' ₴/год. Неявка: '+ctx.money(quote.noShowFee)+' ₴. Вікно прибуття — 15 хвилин.</p><p>Новий резерв: '+ctx.money(quote.guarantee)+' ₴; '+(quote.additionalHold>=0?'додатково заблокуємо ':'розблокуємо ')+ctx.money(Math.abs(quote.additionalHold))+' ₴.</p></div>';f.querySelector('[type="submit"]').textContent='Підтвердити перенесення';return;}
                await ctx.api('/bookings/'+id+'/reschedule',{arrivalAt:quote.arrivalAt,expectedArrivalAt:quote.oldArrivalAt,expectedRate:quote.hourlyRate,requestId:request});d.close();await ctx.route();ctx.toast('Бронювання перенесено.');
            });$('completion-form').elements.arrival.oninput=()=>{quote=null;$('reschedule-terms').textContent='Перевірте умови для нового часу.';$('completion-form').querySelector('[type="submit"]').textContent='Перевірити умови';};
        }
    }catch(error){ctx.toast(error.message,true);}finally{b.disabled=false;}
});
