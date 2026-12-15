let ctx;
const $ = id => document.getElementById(id);
export function bindJourneyTools(context) { ctx = context; }

export async function supportMarkup(context) {
    ctx = context;
    const requests = await ctx.api('/support');
    return '<section class="panel"><h2>Мої звернення</h2>' +
        (requests.length ? requests.map(r => '<div class="support-item"><strong>' + ctx.esc(r.zoneName + ' · ' + r.spotNumber) +
            '</strong><p>' + ctx.esc(r.description) + '</p><span class="small muted">' + ctx.date(r.createdAt) +
            ' · ' + (r.resolvedAt ? 'Опрацьовано' : 'Очікує оператора') + '</span>' +
            (r.resolution ? '<p class="support-reply">' + ctx.esc(r.resolution) + '</p>' : '') + '</div>').join('') :
            '<p class="muted">Якщо виникне проблема, повідомте про неї з активної броні, стоянки або абонемента.</p>') + '</section>';
}

function showForm(title, fields, submitText, handler) {
    const dialog = $('journey-dialog');
    dialog.innerHTML = '<div class="dialog-head"><h2>' + ctx.esc(title) + '</h2>' + ctx.close('journey-dialog') +
        '</div><form id="journey-form">' + fields + '<p class="form-error" role="alert"></p><button class="btn lime" type="submit">' +
        submitText + '</button></form>';
    dialog.showModal();
    $('journey-form').onsubmit = async event => {
        event.preventDefault();
        const form = event.target, submit = form.querySelector('[type="submit"]');
        submit.disabled = true;
        try {
            await handler(Object.fromEntries(new FormData(form)));
            dialog.close(); await ctx.route();
        } catch (error) { form.querySelector('.form-error').textContent = error.message; }
        finally { submit.disabled = false; }
    };
}

document.addEventListener('click', async event => {
    const button = event.target.closest('[data-action^="journey-"]');
    if (!button || !ctx) return;
    const id = Number(button.dataset.id);
    if (!ctx.state.user) { ctx.openAuth(); return; }
    button.disabled = true;
    try {
        const action = button.dataset.action;
        if (action === 'journey-favorite') {
            const zone = ctx.state.zones.find(z => z.id === id);
            await ctx.api('/favorites/' + id, { favorite: !zone.isFavorite });
            await ctx.homeData(); return;
        }
        if (action === 'journey-change-car') {
            const profile = await ctx.api('/profile');
            const selected = ctx.state.activity?.booking?.vehicleId;
            showForm('Змінити автомобіль', '<p class="small muted">Місце й таймер бронювання залишаться тими самими.</p>' +
                '<label>Автомобіль<select name="vehicleId" aria-label="Автомобіль">'+(!ctx.state.activity?.booking?.hasEntryCamera?'<option value="">Без прив’язки автомобіля</option>':'') + profile.vehicles.map(v =>
                    '<option value="' + v.id + '" ' + (v.id === selected ? 'selected' : '') + '>' + ctx.esc(v.plate + (v.label?' · '+v.label:'')) + '</option>').join('') +
                '</select></label>', 'Зберегти', async values => {
                    await ctx.api('/bookings/' + id + '/vehicle', { vehicleId: values.vehicleId?Number(values.vehicleId):null });
                    ctx.toast('Автомобіль змінено без продовження таймера.');
                });
            return;
        }
        if (action === 'journey-archive-car') {
            if (!await ctx.confirm('Прибрати автомобіль?', 'Він зникне зі списку вибору. Історія стоянок залишиться. Повторне додавання того самого номера відновить авто.', 'Прибрати')) return;
            await ctx.api('/vehicles/' + id + '/archive', {}); await ctx.route(); return;
        }
        if (action === 'journey-report') {
            showForm('Повідомити про проблему', '<label>Що сталося?<textarea name="message" rows="4" minlength="5" maxlength="500" required placeholder="Наприклад, місце зайняте іншим авто"></textarea></label>' +
                '<p class="small muted">Оператор побачить звернення в пульті. Відповідь збережеться у вашому профілі.</p>',
                'Надіслати', async values => {
                    await ctx.api('/support', { spotId: id, message: values.message });
                    ctx.toast('Звернення передано оператору.');
                });
        }
    } catch (error) { ctx.toast(error.message, true); }
    finally { button.disabled = false; }
});
