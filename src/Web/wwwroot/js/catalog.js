let context;
let selectedZone = null;
let includeArchived = false;
const $ = id => document.getElementById(id);
const types = { Standard: 'Звичайне', Charging: 'Зарядка', Accessible: 'Доступне' };

export async function renderCatalog(ctx) {
    context = ctx;
    const { api, state, esc, button } = ctx;
    state.catalog = await api('/admin/catalog');
    const zones = state.catalog.zones.filter(z => z.isActive || includeArchived);
    if (!zones.some(z => z.id === selectedZone)) selectedZone = zones[0]?.id ?? null;
    $('catalog-settings').innerHTML = `
        <section class="panel">
            <div class="panel-title"><div><h2>Парковки</h2>
            <p class="small muted">Архівування зберігає бронювання, сесії та платежі.</p></div>
            ${button('Додати парковку', 'catalog-zone', '', 'lime')}</div>
            <label class="check-field"><input id="catalog-archived" type="checkbox" ${includeArchived ? 'checked' : ''}>Показувати архівні парковки</label>
            <div class="table-wrap"><table><thead><tr>
            <th>Назва й адреса</th><th>Стан</th><th>Дії</th></tr></thead><tbody>
            ${zones.map(z => `<tr><td><strong>${esc(z.name)}</strong><br>
                <span class="small">${esc((state.catalog.cities.find(c => c.id === z.cityId)?.name || '') + ' · ' + z.address)}</span></td>
                <td>${z.isActive ? 'Працює' : 'В архіві'}</td>
                <td>${button('Редагувати', 'catalog-zone', z.id, 'compact light')}
                ${button('Місця', 'catalog-select', z.id, 'compact outline')}</td></tr>`).join('')}
            </tbody></table></div>
            ${zones.length ? '' : '<p class="muted">Додайте першу парковку.</p>'}
        </section>
        <section class="panel">
            <div class="panel-title"><div><h2>Місця та датчики</h2>
            <p class="small muted">Нове місце недоступне для бронювання до підключення датчика.</p></div>
            ${selectedZone ? button('Додати місце', 'catalog-spot', '', 'lime') : ''}</div>
            <label>Парковка<select id="catalog-zone">
                ${zones.map(z => `<option value="${z.id}" ${z.id === selectedZone ? 'selected' : ''}>
                ${esc(z.name)}${z.isActive ? '' : ' · архів'}</option>`).join('')}
            </select></label><div id="catalog-spots"></div>
        </section>`;
    renderSpots();
}

function renderSpots() {
    const { state, esc, button, badge } = context;
    const spots = state.catalog.spots.filter(s => s.zoneId === selectedZone);
    $('catalog-spots').innerHTML = spots.length ? `
        <div class="table-wrap"><table><thead><tr>
        <th>Місце</th><th>Тип</th><th>Стан</th><th>Датчик</th><th>Дії</th>
        </tr></thead><tbody>${spots.map(s => `
            <tr><td><strong>${esc(s.number)}</strong></td><td>${types[s.typeCode]}</td>
            <td>${s.isActive ? badge(s.status) : '<span class="tag gray">Архів</span>'}</td>
            <td>${s.sensorId ? esc(s.serialNumber) : 'Не підключено'}</td>
            <td>${button('Редагувати', 'catalog-spot', s.id, 'compact light')}
            ${button(s.sensorId ? 'Датчик' : 'Прив’язати датчик', 'catalog-sensor', s.id, 'compact outline')}</td>
            </tr>`).join('')}</tbody></table></div>`
        : '<p class="muted">У цій парковці ще немає місць.</p>';
}

function field(name, label, value = '', options = '') {
    return `<label>${label}<input name="${name}" value="${context.esc(value)}" ${options}></label>`;
}
function checkbox(name, label, checked) {
    return `<label class="check-field"><input name="${name}" type="checkbox" ${checked ? 'checked' : ''}>${label}</label>`;
}
function showForm(kind, id) {
    const { state, esc } = context;
    const dialog = $('catalog-dialog');
    let title, fields;
    if (kind === 'zone') {
        const z = state.catalog.zones.find(z => z.id === id);
        title = z ? 'Редагувати парковку' : 'Нова парковка';
        fields = '<label>Місто<select name="cityId" aria-label="Місто парковки">' +
            state.catalog.cities.map(c => '<option value="' + c.id + '" ' + (c.id === (z?.cityId || state.cityId) ? 'selected' : '') + '>' + esc(c.name) + '</option>').join('') + '</select></label>' +
            field('name', 'Назва', z?.name, 'required maxlength="120"')
            + field('address', 'Адреса', z?.address, 'required maxlength="200"')
            + field('district', 'Район', z?.district, 'required maxlength="80"')
            + `<label>Опис в’їзду<textarea name="description" required maxlength="300" rows="2">${esc(z?.description || '')}</textarea></label>`
            + '<div class="form-grid">'
            + field('latitude', 'Широта', z?.latitude ?? 50.4501, 'type="number" step="any" min="-90" max="90" required')
            + field('longitude', 'Довгота', z?.longitude ?? 30.5234, 'type="number" step="any" min="-180" max="180" required')
            + '</div>'
            + (z ? '<p class="small muted">Погодинну ставку змінюйте в розділі «Тарифи» нижче.</p>'
                : field('hourlyRate', 'Початковий тариф, ₴/год', 30, 'type="number" min="0" max="10000" step="0.01" required'))
            + field('monthlyRate', 'Місячна оренда, ₴ (порожньо — не пропонувати)', z?.monthlyRate ?? '', 'type="number" min="0" max="100000" step="0.01"')
            + checkbox('isCovered', 'Крита парковка', z?.isCovered)
            + checkbox('hasEntryCamera','Камера перевірки номера на в’їзді',z?.hasEntryCamera)
            + checkbox('hasArrivalPocket','Облаштована заїзна кишеня',z?.hasArrivalPocket??true)
            + checkbox('isActive', 'Парковка працює', z?.isActive ?? true);
    } else if (kind === 'spot') {
        const s = state.catalog.spots.find(s => s.id === id);
        const zone = state.catalog.zones.find(z => z.id === (s?.zoneId ?? selectedZone));
        title = s ? 'Редагувати місце' : 'Нове місце';
        fields = `<p class="small muted">${esc(zone.name)}. Прив’язування до парковки зберігається.</p>`
            + field('number', 'Номер місця', s?.number, 'required maxlength="10" pattern="[A-Za-z0-9-]+"')
            + `<label>Тип<select name="typeCode" aria-label="Тип">${Object.entries(types).map(([key, name]) =>
                `<option value="${key}" ${s?.typeCode === key ? 'selected' : ''}>${name}</option>`).join('')}</select></label>`
            + checkbox('isActive', 'Місце використовується', s?.isActive ?? true)
            + '<p class="small muted">Архівувати можна тільки вільне місце без активної броні або сесії.</p>';
    } else {
        const s = state.catalog.spots.find(s => s.id === id);
        title = s.sensorId ? 'Параметри датчика' : 'Прив’язати датчик';
        fields = `<p class="small muted">Місце ${esc(s.number)}. Серійний номер і прив’язування зберігають історію пристрою.</p>`
            + field('serialNumber', 'Серійний номер', s.serialNumber ?? '', `required maxlength="40" pattern="[A-Za-z0-9-]+" ${s.sensorId ? 'readonly' : ''}`)
            + checkbox('isSimulated', 'Демонстраційний датчик з автоматичним підтвердженням зв’язку', s.isSimulated ?? true)
            + checkbox('isEnabled', 'Приймати сигнали', s.isEnabled ?? true)
            + '<p class="small muted">Фізичний датчик надсилає події через API. До першого стабільного сигналу стан невідомий.</p>';
    }
    dialog.innerHTML = `<div class="dialog-head"><h2>${title}</h2>
        <button class="icon-btn" data-action="catalog-close" aria-label="Закрити">×</button></div>
        <form id="catalog-form" data-kind="${kind}" data-id="${id || ''}">
        ${fields}<p class="form-error" role="alert"></p>
        <button class="btn lime" type="submit">Зберегти</button></form>`;
    dialog.showModal();
}

document.addEventListener('change', async event => {
    if (!context) return;
    if (event.target.id === 'catalog-archived') {
        includeArchived = event.target.checked;
        await renderCatalog(context);
        return;
    }
    if (event.target.id !== 'catalog-zone') return;
    selectedZone = Number(event.target.value);
    renderSpots();
});
document.addEventListener('click', async event => {
    const button = event.target.closest('[data-action^="catalog-"]');
    if (!button || !context) return;
    const action = button.dataset.action;
    const id = Number(button.dataset.id);
    if (action === 'catalog-close') { $('catalog-dialog').close(); return; }
    if (action === 'catalog-select') {
        selectedZone = id;
        $('catalog-zone').value = String(id);
        renderSpots();
        $('catalog-spots').scrollIntoView({ behavior: 'smooth', block: 'center' });
        return;
    }
    showForm(action.slice('catalog-'.length), id);
});
document.addEventListener('submit', async event => {
    const form = event.target;
    if (form.id !== 'catalog-form' || !context) return;
    event.preventDefault();
    const { api, state, route, toast } = context;
    const kind = form.dataset.kind;
    const id = Number(form.dataset.id);
    const values = Object.fromEntries(new FormData(form));
    const submit = form.querySelector('[type="submit"]');
    submit.disabled = true;
    form.querySelector('.form-error').textContent = '';
    try {
        if (kind === 'zone') {
            const old = state.catalog.zones.find(z => z.id === id);
            const result = await api('/admin/zones' + (id ? '/' + id : ''), {
                name: values.name, address: values.address, district: values.district,
                description: values.description, latitude: Number(values.latitude),
                longitude: Number(values.longitude), isCovered: !!values.isCovered, hasEntryCamera:!!values.hasEntryCamera,hasArrivalPocket:!!values.hasArrivalPocket,
                isActive: !!values.isActive, cityId: Number(values.cityId), monthlyRate: values.monthlyRate === '' ? null : Number(values.monthlyRate), hourlyRate: old?.hourlyRate ?? Number(values.hourlyRate)
            });
            selectedZone = id || result.id;
        } else if (kind === 'spot') {
            await api(id ? '/admin/spots/' + id : '/admin/zones/' + selectedZone + '/spots', {
                number: values.number, typeCode: values.typeCode, isActive: !!values.isActive
            });
        } else {
            await api('/admin/spots/' + id + '/sensor', {
                serialNumber: values.serialNumber, isSimulated: !!values.isSimulated,
                isEnabled: !!values.isEnabled
            });
        }
        $('catalog-dialog').close();
        toast('Зміни збережено.');
        await route();
    } catch (error) {
        form.querySelector('.form-error').textContent = error.message;
    } finally {
        submit.disabled = false;
    }
});
