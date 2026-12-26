'use strict';
const $ = id => document.getElementById(id);
let analyses = [], configuration = null, loading = false;
let selectedRecommendationId = null;
let key = sessionStorage.getItem('legacyai-key') || '';
$('key').value = key;
const mappings = {
  reservations: { collection: 'Reservations', fields: { id: 'Id', startsAt: 'StartsAt', guests: 'Guests', menuItem: 'MenuItem' } },
  staffShifts: { collection: 'StaffShifts', fields: { id: 'Id', startsAt: 'StartsAt', endsAt: 'EndsAt', role: 'Role' } },
  inventory: { collection: 'InventoryItems', fields: { id: 'Id', name: 'Name', quantity: 'Quantity', unitsPerCover: 'UnitsPerCover' } }
};
$('mappings').value = JSON.stringify(mappings, null, 2);
const year = new Date().getFullYear();
$('week').value = `${year}-12-25`;
function notice(message, error = false) { $('notice').textContent = message; $('notice').className = error ? 'error' : ''; }
async function api(path, method = 'GET', body) {
  const response = await fetch('/api/' + path, {
    method, headers: { 'X-LegacyAI-Key': key, ...(body === undefined ? {} : { 'Content-Type': 'application/json' }) },
    body: body === undefined ? undefined : JSON.stringify(body), cache: 'no-store'
  });
  if (!response.ok) {
    let detail = `Request failed (HTTP ${response.status}).`;
    try { const problem = await response.json(); detail = problem.message || problem.error || detail; } catch { /* Non-JSON proxy errors use the explicit HTTP status. */ }
    throw new Error(detail);
  }
  return response.status === 204 ? null : response.json();
}
async function action(work) {
  try { await work(); } catch (error) { notice(error.message, true); $('setupResult').textContent = error.message; }
}
async function loadConfiguration() {
  configuration = await api('config');
  $('retention').value = configuration.retentionDays;
  $('authorized').textContent = JSON.stringify({
    roots: configuration.authorizedRoots, httpOrigins: configuration.authorizedHttpOrigins,
    modelOrigins: configuration.authorizedModelOrigins
  }, null, 2);
  const selection = $('editSource').value;
  $('editSource').replaceChildren(new Option('New source', ''));
  for (const entry of configuration.sources) $('editSource').add(new Option(entry.definition.displayName || entry.definition.id, entry.definition.id));
  $('editSource').value = selection;
  const inference = configuration.inference;
  $('provider').value = inference.provider; $('modelEndpoint').value = inference.endpoint || ''; $('model').value = inference.model;
  if (configuration.weekStart) $('week').value = configuration.weekStart;
}
async function refresh() {
  if (!key || loading) return;
  loading = true;
  try {
    analyses = await api('recommendations');
    const selection = $('sources').value;
    $('sources').replaceChildren();
    for (const source of analyses) $('sources').add(new Option(`${source.applicationId} / ${source.sourceId}`, source.sourceId));
    if (analyses.some(source => source.sourceId === selection)) $('sources').value = selection;
    render(); notice('Connected. Sources refresh automatically; operational data is never written.');
  } catch (error) { render(); notice(`AI service unavailable: ${error.message} The independent restaurant app is unaffected.`, true); }
  finally { loading = false; }
}
function render() {
  const source = analyses.find(s => s.sourceId === $('sources').value);
  if (!source) { $('grid').textContent = 'No enabled source has reported yet. Complete setup or inspect source errors after the next polling interval.'; $('freshness').textContent = 'No source observations.'; return; }
  const age = source.lastSuccess ? Math.max(0, Math.round((Date.now() - Date.parse(source.lastSuccess)) / 1000)) : null;
  $('freshness').textContent = `${source.status.toUpperCase()} · ${source.message} Source observation/publication age: ${age === null ? 'unknown' : age + ' seconds'}. ${source.status !== 'healthy' || age > 30 ? 'STALE / NOT LIVE: do not treat these results as current.' : ''}`;
  $('freshness').className = source.status !== 'healthy' || age > 30 ? 'warning' : '';
  if (!source.recommendations.length) { $('grid').textContent = 'No valid normalized snapshot. Check source health and reviewed mappings in setup.'; return; }
  const table = document.createElement('table'), head = table.createTHead().insertRow();
  const dayHeader = document.createElement('th'); dayHeader.textContent = 'Day'; head.append(dayHeader);
  for (let hour = 16; hour <= 24; hour++) { const th = document.createElement('th'); th.textContent = hour === 24 ? '12 AM (+1 day)' : `${hour > 12 ? hour - 12 : hour} PM`; head.append(th); }
  const body = table.createTBody();
  for (let day = 0; day < 7; day++) {
    const row = body.insertRow(), slots = source.recommendations.slice(day * 9, day * 9 + 9);
    const th = document.createElement('th'); th.scope = 'row';
    th.textContent = slots[0] ? slots[0].context.startsAt.slice(0, 10) : ''; row.append(th);
    for (const recommendation of slots) {
      const context = recommendation.context, button = document.createElement('button');
      button.className = recommendation.state;
      const staff = context.staffObservationStatus === 'unknown' ? '?' : context.staffScheduled;
      const inventory = context.inventoryObservationStatus === 'unknown' ? 'Inventory unknown' : context.inventoryRisks.length ? 'Inventory risk' : 'No stock shortfall';
      button.textContent = `${recommendation.state.toUpperCase()}\n${context.reservations} bookings · ${context.covers} covers\n${staff} staff / ${context.staffRequired} required\n${inventory}`;
      button.addEventListener('click', () => showEvidence(recommendation));
      row.insertCell().append(button);
    }
  }
  $('grid').replaceChildren(table);
  const selected = source.recommendations.find(r => r.id === selectedRecommendationId);
  if (selected) showEvidence(selected, false);
}
function showEvidence(recommendation, focus = true) {
  selectedRecommendationId = recommendation.id;
  const panel = $('evidence'); panel.replaceChildren();
  const heading = document.createElement('h2'); heading.textContent = `Evidence · ${recommendation.context.startsAt} (${recommendation.context.timeZone})`; panel.append(heading);
  const provenance = document.createElement('p'); provenance.textContent = `Application: ${recommendation.context.applicationId} · adapter: ${recommendation.context.adapterId} · mapping: ${recommendation.context.mappingVersion} · source snapshot: ${recommendation.context.observedAt} · correlation: ${recommendation.context.correlationId}`; panel.append(provenance);
  const recordIds = document.createElement('details'), summary = document.createElement('summary'), ids = document.createElement('pre');
  summary.textContent = `Source record references${recommendation.context.sourceRecordIdsTruncated ? ' (first 100; evidence calculations include all mapped records)' : ''}`;
  ids.textContent = (recommendation.context.sourceRecordIds || []).join('\n'); recordIds.append(summary, ids); panel.append(recordIds);
  const list = document.createElement('ul');
  for (const finding of recommendation.findings) { const li = document.createElement('li'); li.textContent = `[${finding.origin}] ${finding.message} ${finding.evidence}`; list.append(li); }
  if (!recommendation.findings.length) { const li = document.createElement('li'); li.textContent = 'No deterministic rule finding for this slot.'; list.append(li); }
  panel.append(list);
  const explanation = document.createElement('p'); explanation.textContent = `Optional explanation (${recommendation.explanationProvider}; ${recommendation.explanationStatus}): ${recommendation.explanation || 'No AI explanation available. Deterministic evidence remains authoritative.'}`; panel.append(explanation);
  const assumption = document.createElement('p'); assumption.textContent = 'Assumptions: reservations occupy one hour; a server must cover the entire slot; stock is a potential per-slot demand estimate, not a depletion ledger. Empty inventory or schedules do not prove availability. Apply changes manually in the legacy app.'; panel.append(assumption);
  if (focus) panel.focus();
}
function sourceDefinition() {
  const location = $('location').value.trim(), adapterType = $('adapter').value;
  return {
    version: 1, id: $('sourceId').value.trim(), applicationId: $('applicationId').value.trim(),
    displayName: $('displayName').value.trim(), adapterType,
    path: adapterType === 'http' ? null : location, endpoint: adapterType === 'http' ? location : null,
    bearerToken: $('bearer').value || null, timeZone: $('timezone').value, mappingVersion: $('mappingVersion').value,
    pollSeconds: Number($('poll').value), enabled: $('enabled').checked, mappings: JSON.parse($('mappings').value),
    rules: { coversPerServer: Number($('ratio').value), seatingCapacity: Number($('capacity').value) },
    http: { itemsProperty: $('itemsProperty').value || null, pageParameter: $('pageParameter').value || null, firstPage: Number($('firstPage').value), maxPages: Number($('maxPages').value), timeoutSeconds: Number($('httpTimeout').value) }
  };
}
function showSetupResult(result) { $('setupResult').textContent = JSON.stringify(result, null, 2); }
$('connect').addEventListener('click', () => action(async () => { key = $('key').value; sessionStorage.setItem('legacyai-key', key); await loadConfiguration(); await refresh(); }));
$('logout').addEventListener('click', () => { sessionStorage.removeItem('legacyai-key'); key = ''; $('key').value = ''; $('bearer').value = ''; $('modelKey').value = ''; analyses = []; configuration = null; $('setupResult').textContent = ''; selectedRecommendationId = null; $('evidence').textContent = 'Connect and select a time slot to view evidence.'; render(); notice('Key forgotten from this tab.'); });
$('dashboardTab').addEventListener('click', () => { $('dashboard').hidden = false; $('setup').hidden = true; });
$('setupTab').addEventListener('click', () => { $('dashboard').hidden = true; $('setup').hidden = false; });
$('sources').addEventListener('change', () => { selectedRecommendationId = null; $('evidence').textContent = 'Select a time slot to view evidence.'; render(); });
$('changeWeek').addEventListener('click', () => action(async () => { const result = await api('calendar', 'PUT', { date: $('week').value }); $('week').value = result.weekStart; notice('Week saved. Waiting for the next source poll.'); }));
$('testAccess').addEventListener('click', () => action(async () => showSetupResult(await api('sources/test', 'POST', sourceDefinition()))));
$('discover').addEventListener('click', () => action(async () => {
  const result = await api('sources/discover', 'POST', sourceDefinition()); showSetupResult(result);
  if (result.suggestedMappings && Object.keys(result.suggestedMappings).length) $('mappings').value = JSON.stringify(result.suggestedMappings, null, 2);
  $('confirmed').checked = false;
}));
$('preview').addEventListener('click', () => action(async () => showSetupResult(await api('sources/preview', 'POST', sourceDefinition()))));
$('wizard').addEventListener('input', event => { if (event.target.id !== 'confirmed') $('confirmed').checked = false; });
$('wizard').addEventListener('submit', event => { event.preventDefault(); action(async () => {
  if (!$('confirmed').checked) throw new Error('Review and confirm the mappings first.');
  const source = sourceDefinition(); showSetupResult(await api(`sources/${encodeURIComponent(source.id)}`, 'PUT', source));
  $('bearer').value = ''; await loadConfiguration(); notice('Source saved. Polling is independent of the legacy application.');
}); });
$('saveInference').addEventListener('click', () => action(async () => {
  showSetupResult(await api('inference', 'PUT', { provider: $('provider').value, endpoint: $('modelEndpoint').value || null, model: $('model').value, apiKey: $('modelKey').value || null, timeoutSeconds: 30, maxTokens: 256 }));
  $('modelKey').value = ''; await loadConfiguration();
}));
$('saveRetention').addEventListener('click', () => action(async () => {
  showSetupResult(await api('retention', 'PUT', { days: Number($('retention').value) }));
}));
$('removeSource').addEventListener('click', () => action(async () => {
  if (!window.confirm('Remove this AI source configuration? The legacy data will not be touched.')) return;
  await api(`sources/${encodeURIComponent($('sourceId').value)}`, 'DELETE'); await loadConfiguration(); await refresh();
}));
$('editSource').addEventListener('change', () => {
  const source = configuration?.sources.find(s => s.definition.id === $('editSource').value)?.definition;
  if (!source) return;
  for (const [id, value] of Object.entries({
    sourceId: source.id, applicationId: source.applicationId, displayName: source.displayName, adapter: source.adapterType,
    location: source.path || source.endpoint || '', timezone: source.timeZone, mappingVersion: source.mappingVersion,
    poll: source.pollSeconds, ratio: source.rules.coversPerServer, capacity: source.rules.seatingCapacity,
    mappings: JSON.stringify(source.mappings, null, 2), itemsProperty: source.http.itemsProperty || '',
    pageParameter: source.http.pageParameter || '', firstPage: source.http.firstPage, maxPages: source.http.maxPages, httpTimeout: source.http.timeoutSeconds
  })) $(id).value = value;
  $('enabled').checked = source.enabled; $('bearer').value = ''; $('confirmed').checked = false;
});
setInterval(refresh, 5000);
if (key) action(async () => { await loadConfiguration(); await refresh(); });
