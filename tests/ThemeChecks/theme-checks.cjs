const fs = require('node:fs');
const vm = require('node:vm');
const assert = require('node:assert/strict');
const path = require('node:path');
const project = path.join(__dirname, '../../Vertex ERP');
const source = fs.readFileSync(path.join(project, 'wwwroot/js/theme.js'), 'utf8');

for (const view of ['Shared/_Layout.cshtml', 'Shared/_LayoutMaster.cshtml', 'Main/Login.cshtml']) {
    const markup = fs.readFileSync(path.join(project, 'Views', view), 'utf8');
    assert.ok(markup.includes('~/js/theme.js'), view + ' must initialize the shared theme');
    assert.ok(markup.includes('~/css/SeasonalTheme.css'), view + ' must load the seasonal styling');
    assert.ok(markup.includes('_SeasonalGreeting'), view + ' must render the greeting');
}

const currentKey = 'vertex.theme.v3.17';
const previousKey = 'vertex.theme.v1.17';
function run(date, saved = {}, { user = '17', brokenStorage = false, hour = 12 } = {}) {
    const properties = {};
    const root = { dataset: { themeUser: user }, style: { setProperty: (key, value) => properties[key] = value } };
    const events = {};
    let tick;
    vm.runInNewContext(source, {
        document: { documentElement: root, addEventListener: () => {}, getElementById: () => null },
        window: { addEventListener: (name, handler) => events[name] = handler },
        Date: class extends Date {
            constructor() { super(date); }
            getHours() { return hour; }
        },
        localStorage: { getItem: key => {
            if (brokenStorage) throw Error();
            return saved[key] ?? null;
        } },
        setInterval: handler => tick = handler
    });
    return { root, properties, events, tick, setDate: value => date = value };
}

const boundaries = [
    ['2026-11-30T18:29:59.999Z', 'standard'],
    ['2026-11-30T18:30:00Z', 'winter'],
    ['2026-12-24T18:29:59.999Z', 'winter'],
    ['2026-12-24T18:30:00Z', 'christmas'],
    ['2026-12-30T18:29:59.999Z', 'christmas'],
    ['2026-12-30T18:30:00Z', 'new-year'],
    ['2027-01-04T18:29:59.999Z', 'new-year'],
    ['2027-01-04T18:30:00Z', 'standard'],
    ['2027-12-25T00:00:00Z', 'standard']
];
for (const [date, expected] of boundaries) {
    assert.equal(run(date).root.dataset.themePreset, expected);
    const login = run(date, {}, { user: '' });
    assert.equal(login.root.dataset.themePreset, expected);
    assert.equal(login.root.dataset.theme, undefined);
}

const standard = '2027-01-05T12:00:00Z';
for (const [hour, expected] of [[0, 'dark'], [5, 'dark'], [6, 'light'], [17, 'light'], [18, 'dark'], [23, 'dark']]) {
    assert.equal(run(standard, {}, { hour }).root.dataset.theme, expected);
}

const saved = { [currentKey]: '{"mode":"diwali"}', [previousKey]: '{"mode":"dark"}' };
const transition = run('2026-12-24T18:29:59Z', saved);
assert.equal(transition.root.dataset.theme, 'light', 'The winter palette applies across accounts');
for (const [date, preset, background] of [
    ['2026-12-24T18:30:00Z', 'christmas', '#eaf2ed'],
    ['2026-12-30T18:30:00Z', 'new-year', '#12132a'],
    ['2027-01-04T18:30:00Z', 'standard', '#07111f']
]) {
    transition.setDate(date);
    transition.tick();
    assert.equal(transition.root.dataset.themePreset, preset);
    assert.equal(transition.properties['--erp-bg'], background);
}
saved[currentKey] = '{"mode":"light"}';
transition.events.storage({ key: 'vertex.theme.v3.18' });
assert.equal(transition.root.dataset.theme, 'dark');
transition.events.storage({ key: currentKey });
assert.equal(transition.root.dataset.theme, 'light');

const light = run(standard, { [currentKey]: '{"mode":"light"}' });
for (const token of ['--erp-bg-1', '--erp-bg-2', '--erp-bg-3']) {
    assert.equal(light.properties[token], '#f3f6fb');
}
const custom = run(standard, { [currentKey]: JSON.stringify({
    mode: 'custom', background: '#abcdef', surface: '#123456', text: '#ffffff', accent: 'url(bad)'
}) });
assert.equal(custom.properties['--erp-bg'], '#abcdef');
assert.equal(custom.properties['--erp-primary'], '#2563eb');
assert.equal(custom.properties['--erp-danger'], '#ffffff');
assert.equal(run(standard, { [currentKey]: 'invalid-json' }).root.dataset.theme, 'light');
assert.equal(run(standard, {}, { brokenStorage: true }).root.dataset.theme, 'light');

function luminance(hex) {
    const channels = hex.slice(1).match(/../g).map(x => parseInt(x, 16) / 255)
        .map(x => x <= .04045 ? x / 12.92 : ((x + .055) / 1.055) ** 2.4);
    return channels[0] * .2126 + channels[1] * .7152 + channels[2] * .0722;
}

for (const date of ['2026-12-09', '2026-12-25', '2026-12-31', standard]) {
    const { properties } = run(date);
    const surface = luminance(properties['--erp-surface']);
    for (const role of ['text', 'text-muted', 'danger', 'success', 'warning']) {
        const text = luminance(properties['--erp-' + role]);
        assert.ok((Math.max(text, surface) + .05) / (Math.min(text, surface) + .05) >= 4.5, role + ' contrast for ' + date);
    }
}
console.log('Seasonal boundaries, login, live transitions, account preferences and contrast passed.');
