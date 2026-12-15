const $=id=>document.getElementById(id);
const categories={Booking:'Бронювання й абонементи',Sensor:'Сигнали датчика',Session:'Стоянки',Finance:'Нарахування та оплати',Service:'Сервісні події'};
export async function openTimeline(ctx,id){
    const dialog=$('journey-dialog'),today=ctx.today(),start=new Date(today+'T12:00:00Z');start.setUTCDate(start.getUTCDate()-29);
    dialog.innerHTML='<div class="dialog-head"><div><h2>Історія паркомісця</h2><p id="timeline-place">Завантажуємо…</p></div>'+ctx.close('journey-dialog')+'</div>'+
        '<form id="timeline-form" class="timeline-filters"><label>Від<input name="from" type="date" value="'+start.toISOString().slice(0,10)+'" required></label><label>До включно<input name="to" type="date" value="'+today+'" required></label><label>Події<select name="category"><option value="">Усі події</option>'+Object.entries(categories).map(([key,label])=>'<option value="'+key+'">'+label+'</option>').join('')+'</select></label><button type="submit" class="btn light">Показати</button></form><p class="small muted">Час Києва, найновіші події зверху. Нарахування та фактичні списання показані окремо. Для замінених місць також видно пов’язані замовлення.</p><p id="timeline-error" class="form-error" role="alert"></p><div id="timeline-content" aria-live="polite"></div>';
    if(!dialog.open)dialog.showModal();
    let page=1,version=0;
    async function load(){
        const current=++version,form=$('timeline-form'),query=new URLSearchParams(new FormData(form));query.set('page',String(page));$('timeline-error').textContent='';
        try{
            const data=await ctx.api('/operator/spots/'+id+'/timeline?'+query);if(current!==version||!dialog.open||!$('timeline-content'))return;page=data.page;
            $('timeline-place').textContent=data.spot.cityName+' · '+data.spot.zoneName+' · '+data.spot.number+(data.spot.isActive?'':' · архівне місце');
            $('timeline-content').innerHTML='<p class="small muted">Подій: '+data.total+'</p>'+(data.items.length?'<ol class="spot-timeline">'+data.items.map(item=>'<li><div class="timeline-meta"><time datetime="'+ctx.esc(item.eventAt)+'">'+ctx.date(item.eventAt)+'</time><span class="tag">'+categories[item.category]+'</span></div><h3>'+ctx.esc(item.title)+'</h3><p class="message-body">'+ctx.esc(item.detail)+'</p><p class="small muted">'+ctx.esc(item.actor||'Система')+(item.reference?' · бронь '+ctx.esc(item.reference):'')+'</p>'+(item.amount!==null?'<strong>'+(item.amount>0&&item.title.startsWith('Повернення')?'+':'')+ctx.money(item.amount)+' ₴</strong>':'')+'</li>').join('')+'</ol>':'<p>За цими фільтрами подій немає.</p>')+
                '<div class="table-pagination"><span>Сторінка '+data.page+' із '+Math.max(1,Math.ceil(data.total/data.pageSize))+'</span><div>'+(data.page>1?'<button type="button" class="btn compact light" data-timeline-page="-1">Назад</button>':'')+' '+(data.page*data.pageSize<data.total?'<button type="button" class="btn compact light" data-timeline-page="1">Далі</button>':'')+'</div></div>';
            $('timeline-content').querySelectorAll('[data-timeline-page]').forEach(b=>b.onclick=async()=>{page+=Number(b.dataset.timelinePage);await load();});
        }catch(error){if(current===version&&$('timeline-error'))$('timeline-error').textContent=error.message;}
    }
    $('timeline-form').onsubmit=async e=>{e.preventDefault();page=1;await load();};await load();
}
