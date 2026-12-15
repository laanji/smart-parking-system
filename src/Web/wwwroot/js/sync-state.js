// Pure presentation policy. Data freshness and server reachability are separate facts.
export function syncPresentation({online,connected,lastDataAt,lastSignalAt,now=Date.now()}){
    const age=lastDataAt?Math.max(0,Math.floor((now-lastDataAt)/1000)):null;
    if(!online)return{state:'offline',text:'Немає підключення до мережі',detail:lastDataAt?'Показуємо дані останнього оновлення.':'Підключіться до мережі, щоб завантажити дані.',age};
    if(!connected)return{state:'reconnecting',text:'Відновлюємо зв’язок із сервером',detail:lastDataAt?'Дані можуть бути застарілими. Непідтверджені дії не повторюються автоматично.':'Очікуємо відповідь сервера.',age};
    if(!lastDataAt)return{state:'waiting',text:'Зв’язок є · завантажуємо дані',detail:'',age};
    if(age>45||lastSignalAt&&now-lastSignalAt>45000)return{state:'stale',text:'Дані потребують оновлення',detail:'Останнє оновлення '+ageLabel(age)+' тому.',age};
    return{state:'fresh',text:age<10?'Оновлено щойно':'Оновлено '+ageLabel(age)+' тому',detail:'Дані відкритого розділу. Стан датчиків перевіряється окремо.',age};
}
function ageLabel(age){return age<60?age+' с':age<3600?Math.floor(age/60)+' хв':Math.floor(age/3600)+' год';}
export function isSectionData(path,section){
    const p=path.split('?')[0];
    return section==='home'?p==='/zones':section==='trips'?p==='/activity':section==='leases'?p==='/leases':section==='operator'?p==='/operator/overview':section==='wallet'?p==='/wallet':section==='profile'?p==='/profile'||p==='/tickets/search'||p==='/support':section==='support'?p==='/tickets/search'||p==='/operator/tickets/search':section==='service'?p==='/operator/service':section==='reports'?p==='/operator/reports':section==='settings'?p.startsWith('/admin/catalog'):section==='help'?p==='/__static__':false;
}
