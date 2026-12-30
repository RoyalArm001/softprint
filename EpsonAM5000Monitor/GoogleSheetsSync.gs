/**
 * Epson Printer Monitor — Live Two-Way Google Sheets Sync v2 (Multi-PC, Non-Summing Dedup)
 *
 * Setup (once):
 * 1. Open your native Google Sheet (File -> Save as Google Sheets if converted from Excel).
 * 2. Go to Extensions -> Apps Script.
 * 3. Paste this entire file into Code.gs and Save.
 * 4. Go to Project Settings (gear icon) -> Script properties -> verify:
 *      Property: SYNC_SECRET
 *      Value:    same random secret entered in Epson Printer Monitor -> Settings -> Google Sheets.
 * 5. Click Deploy -> Manage deployments -> Edit (pencil) -> Version: New version -> Deploy.
 *    (Or Deploy -> New deployment -> Web app -> Execute as: Me, Who has access: Anyone.)
 *
 * Multi-PC / Multi-Printer behavior:
 * - Every printer (e.g. Epson AM-C5000, Epson L6580, HP, Canon...) is strictly separated by Printer name.
 * - Multiple PCs pushing the same (Date, Printer, User) are NEVER summed together!
 *   Instead, the script keeps the authoritative highest value (MAX) and resolves Unknown pages
 *   using MAX(totalPrinted) - sum(knownUsers), so 10 + 10 stays 10 (never 20).
 * - Missing days or remote printers reported by another PC are stored in 'Sync Store' and returned
 *   to every connected PC so local databases backfill automatically.
 * - Managed tabs: Overview, By Printer, Daily Report, Monthly Report, Printers, YYYY-MM, Sync Store.
 *   Any custom tabs you create manually are preserved untouched.
 */

const PROTOCOL_VERSION = 2;
const HEADER_BG = '#235487';
const HEADER_FG = '#FFFFFF';
const SUBHEADER_BG = '#E7EFF7';
const ZEBRA_BG = '#F4F7FB';

const UNKNOWN_HY = 'Անհայտ';
const UNKNOWN_EN = 'Unknown';
const SCAN_HY = 'Սկան (օգտվողը Job History-ում նշված չէ)';
const SCAN_EN = 'Scan (user not listed in Job History)';

function doGet() {
  return jsonResponse({
    ok: true,
    protocolVersion: PROTOCOL_VERSION,
    service: 'Epson Printer Monitor Live Sync v2',
    message: 'Use POST from Epson Printer Monitor with SYNC_SECRET.'
  });
}

function doPost(e) {
  const lock = LockService.getScriptLock();
  if (!lock.tryLock(25000)) {
    return jsonResponse({ ok: false, error: 'Spreadsheet is busy updating. Try again shortly.' });
  }

  try {
    const expectedSecret = PropertiesService.getScriptProperties().getProperty('SYNC_SECRET') || '';
    if (!expectedSecret) {
      return jsonResponse({ ok: false, error: 'SYNC_SECRET is not configured in Apps Script Project Settings.' });
    }

    if (!e || !e.postData || !e.postData.contents) {
      return jsonResponse({ ok: false, error: 'Empty request body.' });
    }

    const payload = JSON.parse(e.postData.contents);
    const providedSecret = String(payload.secret || '');
    if (!timingSafeEqual(providedSecret, expectedSecret)) {
      return jsonResponse({ ok: false, error: 'Invalid sync secret.' });
    }

    const action = String(payload.action || 'sync').toLowerCase();
    const ss = SpreadsheetApp.getActiveSpreadsheet();

    // Load canonical existing dataset from Sync Store (migrates from legacy Daily Report if needed).
    const existingDaily = loadCanonicalDaily(ss);
    const existingPrinters = loadCanonicalPrinters(ss);

    if (action === 'pull') {
      return jsonResponse({
        ok: true,
        protocolVersion: PROTOCOL_VERSION,
        daily: existingDaily,
        printers: existingPrinters,
        dailyRows: existingDaily.length
      });
    }

    const incomingDaily = Array.isArray(payload.daily) ? payload.daily : [];
    const incomingMonthly = Array.isArray(payload.monthly) ? payload.monthly : [];
    const incomingPrinters = Array.isArray(payload.printers) ? payload.printers : [];
    const today = String(payload.today || '');
    const appVersion = String(payload.appVersion || '');
    const sourceHost = String(payload.sourceHost || 'unknown-pc');
    const syncedAt = String(payload.syncedAt || new Date().toISOString());

    // 1. Merge daily rows with strict per-(date, printer) isolation & NON-SUMMING dedup!
    const mergedDaily = mergeDailyRecords(existingDaily, incomingDaily, sourceHost, syncedAt);

    // 2. Merge printer catalog across all PCs/sites (never wipe remote site printers!)
    const mergedPrinters = mergePrinters(existingPrinters, incomingPrinters, sourceHost, syncedAt);

    // 3. Merge monthly summaries from mergedDaily + incomingMonthly (never sum duplicates across PCs!)
    const existingMonthly = loadCanonicalMonthly(ss);
    const mergedMonthly = mergeMonthlyRecords(existingMonthly, incomingMonthly, mergedDaily);

    // 4. Write canonical store tabs
    writeSyncStoreSheet(ss, mergedDaily);
    writePrintersSheet(ss, mergedPrinters);

    const updatedSheets = ['Overview', 'By Printer', 'Daily Report', 'Monthly Report', 'Printers', 'Sync Store'];

    // 5. Write presentation tabs strictly from merged multi-PC data
    writeOverviewSheet(ss, mergedDaily, mergedPrinters, today, appVersion, sourceHost, syncedAt);
    writeByPrinterSheet(ss, mergedDaily, mergedPrinters);
    writeDailyReportSheet(ss, mergedDaily);
    writeMonthlyReportSheet(ss, mergedMonthly);

    // 6. Per-month report tabs (YYYY-MM), newest month right after core tabs
    const monthsSet = {};
    mergedDaily.forEach(r => {
      const m = String(r.date || '').slice(0, 7);
      if (/^\d{4}-\d{2}$/.test(m)) monthsSet[m] = true;
    });
    mergedMonthly.forEach(r => {
      const m = String(r.month || '');
      if (/^\d{4}-\d{2}$/.test(m)) monthsSet[m] = true;
    });
    const months = Object.keys(monthsSet).sort().reverse();
    months.forEach(monthKey => {
      writeSingleMonthSheet(
        ss,
        monthKey,
        mergedDaily.filter(r => String(r.date || '').slice(0, 7) === monthKey),
        mergedMonthly.filter(r => String(r.month || '') === monthKey)
      );
      updatedSheets.push(monthKey);
    });

    // Order managed tabs cleanly at the front without removing any user-created tabs
    const orderedNames = ['Overview', 'By Printer', 'Daily Report', 'Monthly Report', 'Printers']
      .concat(months)
      .concat(['Sync Store']);
    for (let i = 0; i < orderedNames.length; i++) {
      const sh = ss.getSheetByName(orderedNames[i]);
      if (sh) {
        ss.setActiveSheet(sh);
        ss.moveActiveSheet(i + 1);
      }
    }
    const overview = ss.getSheetByName('Overview');
    if (overview) ss.setActiveSheet(overview);

    SpreadsheetApp.flush();
    return jsonResponse({
      ok: true,
      protocolVersion: PROTOCOL_VERSION,
      updatedSheets: updatedSheets,
      dailyRows: mergedDaily.length,
      monthlyRows: mergedMonthly.length,
      months: months,
      daily: mergedDaily,
      printers: mergedPrinters
    });
  } catch (err) {
    return jsonResponse({ ok: false, error: err && err.message ? String(err.message) : String(err) });
  } finally {
    lock.releaseLock();
  }
}

function isUnknownUser(user) {
  const u = String(user || '').trim().toLowerCase();
  return u === UNKNOWN_HY.toLowerCase() || u === UNKNOWN_EN.toLowerCase();
}

function isScanUser(user) {
  const u = String(user || '').trim().toLowerCase();
  return u === SCAN_HY.toLowerCase() || u === SCAN_EN.toLowerCase();
}

function loadCanonicalDaily(ss) {
  const store = ss.getSheetByName('Sync Store');
  if (store && store.getLastRow() >= 2) {
    const vals = store.getRange(2, 1, store.getLastRow() - 1, 7).getValues();
    return vals
      .filter(r => /^\d{4}-\d{2}-\d{2}$/.test(normalizeDate(r[0])) && String(r[1] || '').trim() && String(r[2] || '').trim())
      .map(r => ({
        date: normalizeDate(r[0]),
        printer: String(r[1]).trim(),
        user: String(r[2]).trim(),
        printed: Math.max(0, toInt(r[3])),
        scanned: Math.max(0, toInt(r[4])),
        sourceHost: String(r[5] || '').trim(),
        updatedAt: String(r[6] || '').trim()
      }));
  }

  // Migrate smoothly from legacy v1 'Daily Report' tab if Sync Store doesn't exist yet.
  const legacy = ss.getSheetByName('Daily Report');
  if (legacy && legacy.getLastRow() >= 2) {
    const vals = legacy.getRange(2, 1, legacy.getLastRow() - 1, 6).getValues();
    return vals
      .filter(r => /^\d{4}-\d{2}-\d{2}$/.test(normalizeDate(r[0])) && String(r[1] || '').trim() && String(r[2] || '').trim())
      .map(r => ({
        date: normalizeDate(r[0]),
        printer: String(r[1]).trim(),
        user: String(r[2]).trim(),
        printed: Math.max(0, toInt(r[3])),
        scanned: Math.max(0, toInt(r[4])),
        sourceHost: 'legacy',
        updatedAt: ''
      }));
  }
  return [];
}

function loadCanonicalMonthly(ss) {
  const sheet = ss.getSheetByName('Monthly Report');
  if (!sheet || sheet.getLastRow() < 2) return [];
  const vals = sheet.getRange(2, 1, sheet.getLastRow() - 1, 10).getValues();
  return vals
    .filter(r => /^\d{4}-\d{2}$/.test(String(r[0] || '').trim()) && String(r[1] || '').trim())
    .map(r => ({
      month: String(r[0]).trim(),
      printer: String(r[1]).trim(),
      user: String(r[2] || '').trim(),
      activity: String(r[3] || '').trim(),
      jobs: Math.max(0, toInt(r[4])),
      successful: Math.max(0, toInt(r[5])),
      canceled: Math.max(0, toInt(r[6])),
      printed: Math.max(0, toInt(r[7])),
      scanned: Math.max(0, toInt(r[8]))
    }));
}

function loadCanonicalPrinters(ss) {
  const sheet = ss.getSheetByName('Printers');
  if (!sheet || sheet.getLastRow() < 2) return [];
  const colCount = Math.max(6, Math.min(8, sheet.getLastColumn()));
  const vals = sheet.getRange(2, 1, sheet.getLastRow() - 1, colCount).getValues();
  return vals
    .filter(r => String(r[0] || '').trim())
    .map(r => ({
      name: String(r[0]).trim(),
      address: String(r[1] || '').trim(),
      queueMatch: String(r[2] || '').trim(),
      hasWebConfigPassword: String(r[3] || '').trim().toLowerCase() === 'configured',
      status: String(r[4] || '').trim(),
      lastSynced: String(r[5] || '').trim(),
      printerType: colCount >= 7 ? String(r[6] || '').trim() : '',
      sourceHost: colCount >= 8 ? String(r[7] || '').trim() : '',
      online: null
    }));
}

/**
 * Merges daily records from multiple PCs without ever summing duplicate counts.
 * Keyed strictly by (Date, Printer).
 *  - For each known user: keeps MAX(existing, incoming).
 *  - For total printed: keeps MAX(existingTotal, incomingTotal, sum(knownUsers)).
 *  - Unknown pages = MAX(0, targetTotal - sum(knownUsers)).
 *  - Scans: keeps MAX(existingScan, incomingScan).
 */
function mergeDailyRecords(existingRows, incomingRows, sourceHost, syncedAt) {
  const existingGroups = {};
  const incomingGroups = {};
  const allKeys = {};

  function addToGroup(map, rows, defaultHost, defaultTime) {
    rows.forEach(raw => {
      const date = normalizeDate(raw.date);
      const printer = String(raw.printer || '').trim();
      const user = String(raw.user || '').trim();
      if (!/^\d{4}-\d{2}-\d{2}$/.test(date) || !printer || !user) return;
      const gKey = date + '\u0000' + printer.toLowerCase();
      if (!map[gKey]) map[gKey] = { date: date, printer: printer, rows: [], host: '', updatedAt: '' };
      if (!allKeys[gKey]) allKeys[gKey] = { date: date, printer: printer };
      map[gKey].rows.push({
        user: user,
        printed: Math.max(0, toInt(raw.printed)),
        scanned: Math.max(0, toInt(raw.scanned)),
        host: String(raw.sourceHost || defaultHost || '').trim(),
        updatedAt: String(raw.updatedAt || defaultTime || '').trim()
      });
    });
  }

  addToGroup(existingGroups, existingRows, '', '');
  addToGroup(incomingGroups, incomingRows, sourceHost, syncedAt);

  const merged = [];
  Object.keys(allKeys).sort((a, b) => {
    const ka = allKeys[a];
    const kb = allKeys[b];
    if (ka.date !== kb.date) return kb.date.localeCompare(ka.date); // newest first
    return ka.printer.toLowerCase().localeCompare(kb.printer.toLowerCase());
  }).forEach(gKey => {
    const meta = allKeys[gKey];
    const eg = existingGroups[gKey];
    const ig = incomingGroups[gKey];

    const knownUsers = {};
    const userMeta = {};
    let existingTotal = 0;
    let incomingTotal = 0;
    let existingScan = 0;
    let incomingScan = 0;
    let fallbackHost = '';
    let fallbackTime = '';

    function scanGroup(group, isIncoming) {
      if (!group) return;
      group.rows.forEach(r => {
        if (isIncoming) incomingTotal += r.printed;
        else existingTotal += r.printed;

        if (r.host) fallbackHost = r.host;
        if (r.updatedAt && r.updatedAt >= fallbackTime) fallbackTime = r.updatedAt;

        if (isScanUser(r.user)) {
          if (isIncoming) incomingScan += r.scanned;
          else existingScan += r.scanned;
        } else if (isUnknownUser(r.user)) {
          if (r.scanned > 0) {
            if (isIncoming) incomingScan += r.scanned;
            else existingScan += r.scanned;
          }
        } else {
          const uKey = r.user.toLowerCase();
          const prev = knownUsers[uKey] || { user: r.user, printed: 0 };
          if (r.printed >= prev.printed) {
            knownUsers[uKey] = { user: r.user, printed: r.printed };
            userMeta[uKey] = { host: r.host || fallbackHost, updatedAt: r.updatedAt || fallbackTime };
          }
          if (r.scanned > 0) {
            if (isIncoming) incomingScan += r.scanned;
            else existingScan += r.scanned;
          }
        }
      });
    }

    scanGroup(eg, false);
    scanGroup(ig, true);

    const knownKeys = Object.keys(knownUsers).sort();
    let knownSum = 0;
    knownKeys.forEach(k => { knownSum += knownUsers[k].printed; });

    const targetTotal = Math.max(existingTotal, incomingTotal, knownSum);
    const unknownPrinted = Math.max(0, targetTotal - knownSum);
    const mergedScan = Math.max(existingScan, incomingScan);

    // Emit rows strictly for this (date, printer)
    const printerRows = [];
    knownKeys.forEach(k => {
      if (knownUsers[k].printed > 0) {
        printerRows.push({
          date: meta.date,
          printer: meta.printer,
          user: knownUsers[k].user,
          printed: knownUsers[k].printed,
          scanned: 0,
          sourceHost: (userMeta[k] && userMeta[k].host) || fallbackHost,
          updatedAt: (userMeta[k] && userMeta[k].updatedAt) || fallbackTime
        });
      }
    });
    if (unknownPrinted > 0) {
      printerRows.push({
        date: meta.date,
        printer: meta.printer,
        user: UNKNOWN_HY,
        printed: unknownPrinted,
        scanned: 0,
        sourceHost: fallbackHost,
        updatedAt: fallbackTime
      });
    }
    if (mergedScan > 0) {
      printerRows.push({
        date: meta.date,
        printer: meta.printer,
        user: SCAN_HY,
        printed: 0,
        scanned: mergedScan,
        sourceHost: fallbackHost,
        updatedAt: fallbackTime
      });
    }
    if (printerRows.length === 0) {
      printerRows.push({
        date: meta.date,
        printer: meta.printer,
        user: UNKNOWN_HY,
        printed: 0,
        scanned: 0,
        sourceHost: fallbackHost,
        updatedAt: fallbackTime
      });
    }

    printerRows.sort((a, b) => (b.printed + b.scanned) - (a.printed + a.scanned) || a.user.localeCompare(b.user));
    printerRows.forEach(r => merged.push(r));
  });

  return merged;
}

function mergePrinters(existing, incoming, sourceHost, syncedAt) {
  const map = {};
  existing.forEach(p => {
    const key = String(p.name || '').trim().toLowerCase();
    if (!key) return;
    map[key] = {
      name: String(p.name).trim(),
      address: String(p.address || '').trim(),
      queueMatch: String(p.queueMatch || '').trim(),
      hasWebConfigPassword: !!p.hasWebConfigPassword,
      status: String(p.status || '').trim(),
      lastSynced: String(p.lastSynced || '').trim(),
      printerType: String(p.printerType || '').trim(),
      sourceHost: String(p.sourceHost || '').trim(),
      online: p.online
    };
  });
  incoming.forEach(p => {
    const key = String(p.name || '').trim().toLowerCase();
    if (!key) return;
    map[key] = {
      name: String(p.name).trim(),
      address: String(p.address || '').trim(),
      queueMatch: String(p.queueMatch || '').trim(),
      hasWebConfigPassword: !!p.hasWebConfigPassword,
      status: String(p.status || '').trim(),
      lastSynced: syncedAt,
      printerType: String(p.printerType || '').trim(),
      sourceHost: String(p.sourceHost || sourceHost || '').trim(),
      online: p.online
    };
  });
  return Object.keys(map).sort().map(k => map[k]);
}

function mergeMonthlyRecords(existing, incoming, mergedDaily) {
  const map = {};
  function put(r) {
    const month = String(r.month || '').trim();
    const printer = String(r.printer || '').trim();
    const user = String(r.user || '').trim();
    const activity = String(r.activity || '').trim();
    if (!/^\d{4}-\d{2}$/.test(month) || !printer || !user) return;
    const key = [month, printer.toLowerCase(), user.toLowerCase(), activity.toLowerCase()].join('\u0000');
    const prev = map[key];
    const next = {
      month: month,
      printer: printer,
      user: user,
      activity: activity,
      jobs: Math.max(prev ? prev.jobs : 0, Math.max(0, toInt(r.jobs))),
      successful: Math.max(prev ? prev.successful : 0, Math.max(0, toInt(r.successful))),
      canceled: Math.max(prev ? prev.canceled : 0, Math.max(0, toInt(r.canceled))),
      printed: Math.max(prev ? prev.printed : 0, Math.max(0, toInt(r.printed))),
      scanned: Math.max(prev ? prev.scanned : 0, Math.max(0, toInt(r.scanned)))
    };
    map[key] = next;
  }
  existing.forEach(put);
  incoming.forEach(put);

  // Also ensure every (month, printer) present in mergedDaily appears even if no PC sent monthly rows for it.
  const dailyTotals = {};
  mergedDaily.forEach(r => {
    const month = String(r.date || '').slice(0, 7);
    if (!/^\d{4}-\d{2}$/.test(month)) return;
    const printer = String(r.printer || '').trim();
    const user = String(r.user || '').trim();
    if (r.printed > 0) {
      const k = [month, printer.toLowerCase(), user.toLowerCase(), 'տպում'].join('\u0000');
      if (!dailyTotals[k]) dailyTotals[k] = { month: month, printer: printer, user: user, activity: 'Տպում', jobs: 0, successful: 0, canceled: 0, printed: 0, scanned: 0 };
      dailyTotals[k].printed += r.printed;
    }
    if (r.scanned > 0) {
      const k = [month, printer.toLowerCase(), user.toLowerCase(), 'սկան'].join('\u0000');
      if (!dailyTotals[k]) dailyTotals[k] = { month: month, printer: printer, user: user, activity: 'Սկան', jobs: 0, successful: 0, canceled: 0, printed: 0, scanned: 0 };
      dailyTotals[k].scanned += r.scanned;
    }
  });
  Object.keys(dailyTotals).forEach(k => {
    if (!map[k]) {
      // Only add fallback daily sum if no richer monthly job breakdown exists for that (month, printer, user)
      const dt = dailyTotals[k];
      const hasAnyForUser = Object.keys(map).some(mk => {
        const m = map[mk];
        return m.month === dt.month
          && m.printer.toLowerCase() === dt.printer.toLowerCase()
          && m.user.toLowerCase() === dt.user.toLowerCase()
          && ((dt.printed > 0 && m.printed > 0) || (dt.scanned > 0 && m.scanned > 0));
      });
      if (!hasAnyForUser) map[k] = dt;
    }
  });

  return Object.keys(map).map(k => map[k]).sort((a, b) => {
    if (a.month !== b.month) return b.month.localeCompare(a.month);
    const pr = a.printer.toLowerCase().localeCompare(b.printer.toLowerCase());
    if (pr !== 0) return pr;
    return (b.printed + b.scanned) - (a.printed + a.scanned);
  });
}

function writeSyncStoreSheet(ss, mergedDaily) {
  const sheet = getOrResetSheet(ss, 'Sync Store');
  const header = ['Date', 'Printer', 'User', 'Printed', 'Scanned', 'Source Host', 'Updated (UTC)'];
  const values = [header];
  mergedDaily.forEach(r => {
    values.push([safeCell(r.date), safeCell(r.printer), safeCell(r.user), toInt(r.printed), toInt(r.scanned), safeCell(r.sourceHost), safeCell(r.updatedAt)]);
  });
  sheet.getRange(1, 1, values.length, 7).setValues(values);
  sheet.getRange(1, 1, 1, 7).setBackground(HEADER_BG).setFontColor(HEADER_FG).setFontWeight('bold');
  sheet.setFrozenRows(1);
  sheet.autoResizeColumns(1, 7);
}

function writeOverviewSheet(ss, daily, printers, today, appVersion, sourceHost, syncedAt) {
  const sheet = getOrResetSheet(ss, 'Overview');
  let totalPrinted = 0;
  let totalScanned = 0;
  let todayPrinted = 0;
  let todayScanned = 0;

  const byMonth = {};
  const byPrinter = {};

  daily.forEach(r => {
    const p = toInt(r.printed);
    const s = toInt(r.scanned);
    const d = String(r.date || '');
    const m = d.slice(0, 7);
    const pr = String(r.printer || '');
    totalPrinted += p;
    totalScanned += s;
    if (d === today) {
      todayPrinted += p;
      todayScanned += s;
    }
    if (/^\d{4}-\d{2}$/.test(m)) {
      if (!byMonth[m]) byMonth[m] = { printed: 0, scanned: 0, days: {} };
      byMonth[m].printed += p;
      byMonth[m].scanned += s;
      byMonth[m].days[d] = true;
    }
    if (!byPrinter[pr]) byPrinter[pr] = { printed: 0, scanned: 0, days: {} };
    byPrinter[pr].printed += p;
    byPrinter[pr].scanned += s;
    byPrinter[pr].days[d] = true;
  });

  const rows = [
    ['Epson Printer Monitor — Live Multi-PC Report (Non-Summing Sync)', '', '', '', ''],
    ['Last synced (UTC)', safeCell(syncedAt), '', 'Last PC / Version', safeCell(sourceHost + ' / ' + appVersion)],
    ['Today', safeCell(today), '', 'Printers synced', printers.length],
    ['', '', '', '', ''],
    ['Metric', 'Printed pages', 'Scanned pages', 'Total pages', ''],
    ['Today total (all printers)', todayPrinted, todayScanned, todayPrinted + todayScanned, ''],
    ['All-time total (all printers)', totalPrinted, totalScanned, totalPrinted + totalScanned, ''],
    ['', '', '', '', ''],
    ['Monthly Summary', 'Active days', 'Printed pages', 'Scanned pages', 'Total pages']
  ];

  const monthKeys = Object.keys(byMonth).sort().reverse();
  const monthStartRow = rows.length + 1;
  monthKeys.forEach(m => {
    const item = byMonth[m];
    rows.push([m, Object.keys(item.days).length, item.printed, item.scanned, item.printed + item.scanned]);
  });
  const monthEndRow = rows.length;

  rows.push(['', '', '', '', '']);
  const printerHeaderRow = rows.length + 1;
  rows.push(['Printer Summary (Separated)', 'Active days', 'Printed pages', 'Scanned pages', 'Total pages']);
  const printerKeys = Object.keys(byPrinter).sort();
  printerKeys.forEach(pr => {
    const item = byPrinter[pr];
    rows.push([safeCell(pr), Object.keys(item.days).length, item.printed, item.scanned, item.printed + item.scanned]);
  });

  sheet.getRange(1, 1, rows.length, 5).setValues(rows);

  sheet.getRange(1, 1, 1, 5).merge().setBackground(HEADER_BG).setFontColor(HEADER_FG).setFontSize(13).setFontWeight('bold');
  sheet.getRange(5, 1, 1, 5).setBackground(HEADER_BG).setFontColor(HEADER_FG).setFontWeight('bold');
  sheet.getRange(6, 1, 2, 5).setBackground(SUBHEADER_BG).setFontWeight('bold');
  sheet.getRange(9, 1, 1, 5).setBackground(HEADER_BG).setFontColor(HEADER_FG).setFontWeight('bold');
  sheet.getRange(printerHeaderRow, 1, 1, 5).setBackground(HEADER_BG).setFontColor(HEADER_FG).setFontWeight('bold');
  sheet.getRange(2, 1, 2, 1).setFontWeight('bold');
  sheet.getRange(2, 4, 2, 1).setFontWeight('bold');

  if (monthEndRow >= monthStartRow) {
    const bgs = monthKeys.map(m => {
      const total = byMonth[m].printed + byMonth[m].scanned;
      return ['#FFFFFF', '#FFFFFF', '#FFFFFF', '#FFFFFF', usageColor(total)];
    });
    sheet.getRange(monthStartRow, 1, monthKeys.length, 5).setBackgrounds(bgs);
  }

  sheet.getRange(6, 2, 2, 3).setNumberFormat('#,##0');
  if (monthKeys.length > 0) sheet.getRange(monthStartRow, 2, monthKeys.length, 4).setNumberFormat('#,##0');
  if (printerKeys.length > 0) sheet.getRange(printerHeaderRow + 1, 2, printerKeys.length, 4).setNumberFormat('#,##0');
  sheet.setFrozenRows(1);
  sheet.autoResizeColumns(1, 5);
}

function writeByPrinterSheet(ss, daily, printers) {
  const sheet = getOrResetSheet(ss, 'By Printer');
  const header = ['Printer', 'Month', 'Active days', 'Printed pages', 'Scanned pages', 'Total pages', 'Last Host'];
  const values = [header];
  const backgrounds = [header.map(() => HEADER_BG)];

  const agg = {};
  daily.forEach(r => {
    const pr = String(r.printer || '').trim();
    const m = String(r.date || '').slice(0, 7);
    if (!pr || !/^\d{4}-\d{2}$/.test(m)) return;
    const key = pr.toLowerCase() + '\u0000' + m;
    if (!agg[key]) agg[key] = { printer: pr, month: m, days: {}, printed: 0, scanned: 0, host: '' };
    agg[key].days[r.date] = true;
    agg[key].printed += toInt(r.printed);
    agg[key].scanned += toInt(r.scanned);
    if (r.sourceHost) agg[key].host = r.sourceHost;
  });

  const rows = Object.keys(agg).map(k => agg[k]).sort((a, b) => {
    const pr = a.printer.toLowerCase().localeCompare(b.printer.toLowerCase());
    return pr !== 0 ? pr : b.month.localeCompare(a.month);
  });

  rows.forEach((r, i) => {
    const total = r.printed + r.scanned;
    const baseBg = i % 2 === 1 ? ZEBRA_BG : '#FFFFFF';
    values.push([safeCell(r.printer), r.month, Object.keys(r.days).length, r.printed, r.scanned, total, safeCell(r.host)]);
    backgrounds.push([baseBg, baseBg, baseBg, usageColor(r.printed), usageColor(r.scanned), usageColor(total), baseBg]);
  });

  sheet.getRange(1, 1, values.length, 7).setValues(values);
  sheet.getRange(1, 1, values.length, 7).setBackgrounds(backgrounds);
  sheet.getRange(1, 1, 1, 7).setFontColor(HEADER_FG).setFontWeight('bold');
  if (rows.length > 0) sheet.getRange(2, 3, rows.length, 4).setNumberFormat('#,##0');
  sheet.setFrozenRows(1);
  sheet.getRange(1, 1, values.length, 7).createFilter();
  sheet.autoResizeColumns(1, 7);
}

function writeDailyReportSheet(ss, daily) {
  const sheet = getOrResetSheet(ss, 'Daily Report');
  const header = ['Date', 'Printer', 'User', 'Printed pages', 'Scanned pages', 'Total pages', 'Source Host', 'Updated (UTC)'];
  const values = [header];
  const backgrounds = [header.map(() => HEADER_BG)];

  for (let i = 0; i < daily.length; i++) {
    const r = daily[i];
    const printed = toInt(r.printed);
    const scanned = toInt(r.scanned);
    const total = printed + scanned;
    const baseBg = i % 2 === 1 ? ZEBRA_BG : '#FFFFFF';
    values.push([safeCell(r.date), safeCell(r.printer), safeCell(r.user), printed, scanned, total, safeCell(r.sourceHost), safeCell(r.updatedAt)]);
    backgrounds.push([baseBg, baseBg, baseBg, usageColor(printed), usageColor(scanned), usageColor(total), baseBg, baseBg]);
  }

  sheet.getRange(1, 1, values.length, 8).setValues(values);
  sheet.getRange(1, 1, values.length, 8).setBackgrounds(backgrounds);
  sheet.getRange(1, 1, 1, 8).setFontColor(HEADER_FG).setFontWeight('bold');
  if (daily.length > 0) sheet.getRange(2, 4, daily.length, 3).setNumberFormat('#,##0');
  sheet.setFrozenRows(1);
  sheet.getRange(1, 1, values.length, 8).createFilter();
  sheet.autoResizeColumns(1, 8);
}

function writeMonthlyReportSheet(ss, monthly) {
  const sheet = getOrResetSheet(ss, 'Monthly Report');
  const header = ['Month', 'Printer', 'User', 'Activity', 'Jobs', 'Successful', 'Canceled', 'Printed pages', 'Scanned pages', 'Total pages'];
  const values = [header];
  const backgrounds = [header.map(() => HEADER_BG)];

  for (let i = 0; i < monthly.length; i++) {
    const r = monthly[i];
    const printed = toInt(r.printed);
    const scanned = toInt(r.scanned);
    const total = printed + scanned;
    const baseBg = i % 2 === 1 ? ZEBRA_BG : '#FFFFFF';
    values.push([
      safeCell(r.month), safeCell(r.printer), safeCell(r.user), safeCell(r.activity),
      toInt(r.jobs), toInt(r.successful), toInt(r.canceled), printed, scanned, total
    ]);
    backgrounds.push([baseBg, baseBg, baseBg, baseBg, baseBg, baseBg, baseBg, usageColor(printed), usageColor(scanned), usageColor(total)]);
  }

  sheet.getRange(1, 1, values.length, 10).setValues(values);
  sheet.getRange(1, 1, values.length, 10).setBackgrounds(backgrounds);
  sheet.getRange(1, 1, 1, 10).setFontColor(HEADER_FG).setFontWeight('bold');
  if (monthly.length > 0) sheet.getRange(2, 5, monthly.length, 6).setNumberFormat('#,##0');
  sheet.setFrozenRows(1);
  sheet.getRange(1, 1, values.length, 10).createFilter();
  sheet.autoResizeColumns(1, 10);
}

function writePrintersSheet(ss, printers) {
  const sheet = getOrResetSheet(ss, 'Printers');
  const header = ['Name', 'Address', 'Queue Match', 'Web Config', 'Connection', 'Last Synced (UTC)', 'Type', 'Source Host'];
  const values = [header];
  const backgrounds = [header.map(() => HEADER_BG)];

  for (let i = 0; i < printers.length; i++) {
    const p = printers[i];
    const baseBg = i % 2 === 1 ? ZEBRA_BG : '#FFFFFF';
    const statusText = String(p.status || '');
    const statusBg = p.online === true ? '#DCF2DF' : p.online === false ? '#F4CCCC' : baseBg;
    values.push([
      safeCell(p.name), safeCell(p.address), safeCell(p.queueMatch),
      p.hasWebConfigPassword ? 'Configured' : 'Not set',
      safeCell(statusText), safeCell(p.lastSynced), safeCell(p.printerType), safeCell(p.sourceHost)
    ]);
    backgrounds.push([baseBg, baseBg, baseBg, baseBg, statusBg, baseBg, baseBg, baseBg]);
  }

  sheet.getRange(1, 1, values.length, 8).setValues(values);
  sheet.getRange(1, 1, values.length, 8).setBackgrounds(backgrounds);
  sheet.getRange(1, 1, 1, 8).setFontColor(HEADER_FG).setFontWeight('bold');
  sheet.setFrozenRows(1);
  sheet.autoResizeColumns(1, 8);
}

function writeSingleMonthSheet(ss, monthKey, monthDaily, monthMonthly) {
  const sheet = getOrResetSheet(ss, monthKey);
  let printedTotal = 0;
  let scannedTotal = 0;
  monthDaily.forEach(r => {
    printedTotal += toInt(r.printed);
    scannedTotal += toInt(r.scanned);
  });

  const rows = [
    ['Monthly Report — ' + monthKey, '', '', '', '', '', '', '', ''],
    ['Printed pages', printedTotal, 'Scanned pages', scannedTotal, 'Total pages', printedTotal + scannedTotal, '', '', ''],
    ['', '', '', '', '', '', '', '', ''],
    ['Printer', 'User', 'Activity', 'Jobs', 'Successful', 'Canceled', 'Printed pages', 'Scanned pages', 'Total pages']
  ];

  const monthlyStart = rows.length + 1;
  monthMonthly.forEach(r => {
    const p = toInt(r.printed);
    const s = toInt(r.scanned);
    rows.push([
      safeCell(r.printer), safeCell(r.user), safeCell(r.activity),
      toInt(r.jobs), toInt(r.successful), toInt(r.canceled), p, s, p + s
    ]);
  });

  rows.push(['', '', '', '', '', '', '', '', '']);
  const dailyHeaderRow = rows.length + 1;
  rows.push(['Daily Breakdown', 'Printer', 'User', 'Printed pages', 'Scanned pages', 'Total pages', 'Source Host', '', '']);
  const dailyStart = rows.length + 1;
  monthDaily.forEach(r => {
    const p = toInt(r.printed);
    const s = toInt(r.scanned);
    rows.push([safeCell(r.date), safeCell(r.printer), safeCell(r.user), p, s, p + s, safeCell(r.sourceHost), '', '']);
  });

  sheet.getRange(1, 1, rows.length, 9).setValues(rows);
  sheet.getRange(1, 1, 1, 9).merge().setBackground(HEADER_BG).setFontColor(HEADER_FG).setFontSize(13).setFontWeight('bold');
  sheet.getRange(2, 1, 1, 6).setBackground(SUBHEADER_BG).setFontWeight('bold');
  sheet.getRange(4, 1, 1, 9).setBackground(HEADER_BG).setFontColor(HEADER_FG).setFontWeight('bold');
  sheet.getRange(dailyHeaderRow, 1, 1, 7).setBackground(HEADER_BG).setFontColor(HEADER_FG).setFontWeight('bold');

  if (monthMonthly.length > 0) {
    sheet.getRange(monthlyStart, 4, monthMonthly.length, 6).setNumberFormat('#,##0');
    const bgs = monthMonthly.map((r, i) => {
      const base = i % 2 === 1 ? ZEBRA_BG : '#FFFFFF';
      const p = toInt(r.printed);
      const s = toInt(r.scanned);
      return [base, base, base, base, base, base, usageColor(p), usageColor(s), usageColor(p + s)];
    });
    sheet.getRange(monthlyStart, 1, monthMonthly.length, 9).setBackgrounds(bgs);
  }
  if (monthDaily.length > 0) {
    sheet.getRange(dailyStart, 4, monthDaily.length, 3).setNumberFormat('#,##0');
    const bgs = monthDaily.map((r, i) => {
      const base = i % 2 === 1 ? ZEBRA_BG : '#FFFFFF';
      const p = toInt(r.printed);
      const s = toInt(r.scanned);
      return [base, base, base, usageColor(p), usageColor(s), usageColor(p + s), base];
    });
    sheet.getRange(dailyStart, 1, monthDaily.length, 7).setBackgrounds(bgs);
  }
  sheet.getRange(2, 2).setNumberFormat('#,##0');
  sheet.getRange(2, 4).setNumberFormat('#,##0');
  sheet.getRange(2, 6).setNumberFormat('#,##0');
  sheet.setFrozenRows(1);
  sheet.autoResizeColumns(1, 9);
}

function getOrResetSheet(ss, name) {
  let sheet = ss.getSheetByName(name);
  if (!sheet) {
    sheet = ss.insertSheet(name);
  } else {
    const existingFilter = sheet.getFilter();
    if (existingFilter) existingFilter.remove();
    sheet.clearContents();
    sheet.clearFormats();
  }
  return sheet;
}

function normalizeDate(val) {
  if (val instanceof Date && !isNaN(val.getTime())) {
    const y = val.getFullYear();
    const m = String(val.getMonth() + 1).padStart(2, '0');
    const d = String(val.getDate()).padStart(2, '0');
    return y + '-' + m + '-' + d;
  }
  const s = String(val == null ? '' : val).trim();
  const match = s.match(/^(\d{4}-\d{2}-\d{2})/);
  return match ? match[1] : s;
}

function usageColor(pages) {
  const value = Math.max(0, pages);
  if (value < 51) return '#DCF2DF';
  if (value < 100) return '#FFF4CC';
  if (value < 150) return '#FCE4D6';
  return '#F4CCCC';
}

function toInt(value) {
  const n = Number(value);
  return Number.isFinite(n) ? Math.round(n) : 0;
}

function safeCell(value) {
  const s = String(value == null ? '' : value);
  if (/^[=+\-@\t\r]/.test(s)) return "'" + s;
  return s;
}

function timingSafeEqual(a, b) {
  if (a.length !== b.length) return false;
  let diff = 0;
  for (let i = 0; i < a.length; i++) {
    diff |= a.charCodeAt(i) ^ b.charCodeAt(i);
  }
  return diff === 0;
}

function jsonResponse(obj) {
  return ContentService
    .createTextOutput(JSON.stringify(obj))
    .setMimeType(ContentService.MimeType.JSON);
}
