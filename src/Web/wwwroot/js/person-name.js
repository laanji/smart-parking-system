let ctx;
export function personNameMarkup(account,context){
    ctx=context;const field=(label,name,value,autocomplete,required)=>'<label>'+label+'<input name="'+name+'" autocomplete="'+autocomplete+'" maxlength="80" value="'+ctx.esc(value||'')+'" '+(required?'required':'')+'></label>';
    return '<section class="panel"><h2>Особисті дані</h2>'+(account.nameNeedsReview?'<p class="notice">Зі старого профілю збережено ім’я «'+ctx.esc(account.fullName)+'». Уточніть його частини нижче.</p>':'')+
        '<form id="person-name-form">'+field('Ім’я','firstName',account.firstName,'given-name',true)+field('Прізвище','lastName',account.lastName,'family-name',true)+field('По батькові · необов’язково','patronymic',account.patronymic,'additional-name',false)+'<p class="form-error" role="alert"></p><button type="submit" class="btn lime">Зберегти особисті дані</button></form></section>';
}
document.addEventListener('submit',async event=>{
    const form=event.target;if(form.id!=='person-name-form'||!ctx)return;event.preventDefault();
    const button=form.querySelector('[type="submit"]');button.disabled=true;
    try{const result=await ctx.api('/profile/name',Object.fromEntries(new FormData(form)));ctx.state.user.name=result.name;await ctx.route();ctx.toast('Особисті дані збережено.');}
    catch(error){form.querySelector('.form-error').textContent=error.message;}
    finally{button.disabled=false;}
});
