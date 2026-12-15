import {esc,date} from './api.js?v=20261210-consistency3';
let map, markers, signature = '';
let currentZones = [], selectZone;

function renderMarkers() {
    if (!map || !markers) return;
    markers.clearLayers();
    const groups = [];
    for (const zone of currentZones) {
        const point = map.latLngToContainerPoint([zone.latitude, zone.longitude]);
        const group = map.getZoom() < 15 ? groups.find(g => g.point.distanceTo(point) < 80) : null;
        if (group) group.zones.push(zone); else groups.push({ point, zones: [zone] });
    }
    for (const group of groups) {
        const items = group.zones;
        const lat = items.reduce((sum, z) => sum + z.latitude, 0) / items.length;
        const lng = items.reduce((sum, z) => sum + z.longitude, 0) / items.length;
        const free = items.reduce((sum, z) => sum + z.freeSpots, 0);
        const plural = items.length >= 2 && items.length <= 4 ? 'парковки' : 'парковок';
        const label = items.length===1 ? (items[0].maintenanceEndsAt && map.getZoom()>=15 ? '⚒ '+(new Date(items[0].maintenanceStartsAt)>new Date()?'з '+date(items[0].maintenanceStartsAt):'до '+date(items[0].maintenanceEndsAt)) : (items[0].maintenanceEndsAt?'⚒ ':'')+Number(items[0].hourlyRate)+' ₴/год') : items.length+' '+plural;
        const title = items.length === 1 ? items[0].name + ': ' + free + ' вільних' :
            items.length + ' ' + plural + ' · ' + free + ' вільних місць. Натисніть, щоб наблизити.';
        const marker = L.marker([lat, lng], {
            icon: L.divIcon({ className: '', html: '<div class="map-pin' + (!free ? ' no-free' : '') +
                '"><b>' + free + '</b>' + label + '</div>', iconAnchor: [48, 18] }),
            keyboard: true, title
        }).addTo(markers);
        if(items.length===1&&items[0].maintenanceEndsAt){const z=items[0];marker.bindTooltip(esc(z.name)+': '+(new Date(z.maintenanceStartsAt)>new Date()?'Роботи з '+date(z.maintenanceStartsAt):'Роботи до '+date(z.maintenanceEndsAt))+'<br>'+esc(z.maintenanceReason));}
        marker.on('click', () => items.length === 1 ? selectZone(items[0].id) :
            map.fitBounds(items.map(z => [z.latitude, z.longitude]), { padding: [65, 65], maxZoom: 16 }));
    }
}

export function showMap(zones, onSelect, city) {
    const container = document.getElementById('parking-map');
    if (!container) return;
    currentZones = zones; selectZone = onSelect;
    if (!window.L) {
        container.innerHTML = '<div class="map-unavailable">Карта недоступна. Оберіть парковку зі списку.</div>';
        return;
    }
    if (!map || map.getContainer() !== container) {
        if (map) map.remove();
        map = L.map(container, { zoomControl: false, scrollWheelZoom: false }).setView([city.latitude, city.longitude], 12);
        L.tileLayer('https://tile.openstreetmap.org/{z}/{x}/{y}.png', {
            maxZoom: 19, attribution: '&copy; <a href="https://www.openstreetmap.org/copyright" target="_blank" rel="noopener">OpenStreetMap</a>'
        }).addTo(map);
        L.control.zoom({ position: 'bottomright' }).addTo(map);
        markers = L.layerGroup().addTo(map);
        map.on('zoomend', renderMarkers);
        signature = '';
    }
    const next = city.id + ':' + zones.map(z => z.id).sort((a, b) => a - b).join(',');
    if (next !== signature) {
        signature = next;
        if (zones.length > 1) map.fitBounds(zones.map(z => [z.latitude, z.longitude]), { padding: [65, 75], maxZoom: 14 });
        else if (zones.length === 1) map.setView([zones[0].latitude, zones[0].longitude], 15);
        else map.setView([city.latitude, city.longitude], 12);
    }
    renderMarkers();
    setTimeout(() => map.invalidateSize(), 80);
}
