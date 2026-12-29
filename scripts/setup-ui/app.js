const statusLine = document.getElementById('statusLine');
const checkBtn = document.getElementById('checkBtn');
const startBtn = document.getElementById('startBtn');
const resultsTable = document.getElementById('resultsTable');
const resultsBody = document.getElementById('resultsBody');

function setStatus(text) {
  statusLine.textContent = text;
}

function renderChecks(checks) {
  resultsBody.innerHTML = '';
  for (const check of checks) {
    const row = document.createElement('tr');
    const statusClass = check.status || 'warn';
    const fixSteps = Array.isArray(check.fixSteps) ? check.fixSteps : [];
    const references = Array.isArray(check.references) ? check.references : [];
    const stepsHtml = fixSteps.length
      ? `<ol class="fix-steps">${fixSteps.map(step => `<li>${step}</li>`).join('')}</ol>`
      : (check.fix ? `<div>${check.fix}</div>` : '<div>—</div>');
    const linksHtml = references.length
      ? `<div class="fix-links">${references
          .filter(link => link && link.url)
          .map(link => `<a href="${link.url}" target="_blank" rel="noopener noreferrer">${link.title || link.url}</a>`)
          .join('<br>')}</div>`
      : '';
    row.innerHTML = `
      <td>${check.id || ''}</td>
      <td class="${statusClass}">${(check.status || '').toUpperCase()}</td>
      <td>${check.message || ''}</td>
      <td>${stepsHtml}${linksHtml}</td>
    `;
    resultsBody.appendChild(row);
  }
  resultsTable.hidden = false;
}

async function postJson(path, payload) {
  const response = await fetch(path, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(payload || {})
  });
  const data = await response.json();
  if (!response.ok) {
    throw new Error(data.error || `Request failed (${response.status})`);
  }
  return data;
}

async function runPreflight() {
  setStatus('Running preflight checks...');
  checkBtn.disabled = true;
  startBtn.disabled = true;
  try {
    const data = await postJson('/api/preflight', {});
    const report = data.report;
    renderChecks(report.checks || []);
    const status = (report.overallStatus || '').toLowerCase();
    if (status === 'pass' || status === 'warn') {
      setStatus(`Preflight ${status}. You can start the companion.`);
      startBtn.disabled = false;
    } else {
      setStatus('Preflight failed. Resolve blockers and run checks again.');
    }
  } catch (error) {
    setStatus(`Preflight failed to run: ${error.message}`);
  } finally {
    checkBtn.disabled = false;
  }
}

async function startCompanion() {
  setStatus('Starting companion lifecycle...');
  startBtn.disabled = true;
  checkBtn.disabled = true;
  try {
    const data = await postJson('/api/start', {});
    setStatus('Companion started. Redirecting...');
    window.location.href = data.companionUrl;
  } catch (error) {
    setStatus(`Start failed: ${error.message}`);
    checkBtn.disabled = false;
    startBtn.disabled = false;
  }
}

checkBtn.addEventListener('click', runPreflight);
startBtn.addEventListener('click', startCompanion);
runPreflight();
