/**
 * Epson Printer Monitor — Live Google Sheets Sync (Apps Script Web App)
 *
 * Setup (once):
 * 1. Convert your Excel file (Printer.xls) to a native Google Sheet:
 *    open it in Google Sheets -> File -> Save as Google Sheets.
 *    (Or create a new blank sheet at https://sheets.new)
 * 2. In the Google Sheet, go to Extensions -> Apps Script.
 * 3. Paste this entire file into Code.gs and Save.
 * 4. Go to Project Settings (gear icon) -> Script properties -> Add script property:
 *      Property: SYNC_SECRET
 *      Value:    a strong random secret (copy the same value into the app's Settings).
 * 5. Click Deploy -> New deployment -> Select type: Web app
 *      Execute as:      Me
 *      Who has access:  Anyone
 *    Click Deploy, authorize, and copy the Web app URL (https://script.google.com/macros/s/.../exec).
 * 6. Paste the Web app URL and SYNC_SECRET into Epson Printer Monitor -> Settings -> Google Sheets Live Sync.
 *
 * Note: This script only updates its managed tabs (Overview, Daily Report, Monthly Report,
 * Printers, and YYYY-MM monthly tabs). Any custom tabs you create manually are preserved.
 */

const HEADER_BG = '#235487';
const HEADER_FG = '#FFFFFF';
const SUBHEADER_BG = '#E7EFF7';
const ZEBRA_BG = '#F4F7FB';

function doGet() {
  return jsonResponse({
    ok: true,
    service: 'Epson Printer Monitor Live Sync',
    message: 'Use POST from Epson Printer Monitor with SYNC_SECRET.'
  });
}

function doPost(e) {
  const lock = LockService.getScriptLock();
  if (!lock.tryLock(20000)) {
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

    const daily = Array.isArray(payload.daily) ? payload.daily : [];
    const monthly = Array.isArray(payload.monthly) ? payload.monthly : [];
    const printers = Array.isArray(payload.printers) ? payload.printers : [];
    const today = String(payload.today || '');
    const appVersion = String(payload.appVersion || '');
    const syncedAt = String(payload.syncedAt || new Date().toISOString());

    const ss = SpreadsheetApp.getActiveSpreadsheet();
    const updatedSheets = [];

    // 1. Overview tab
    writeOverviewSheet(ss, daily, monthly, printers, today, appVersion, syncedAt);
    updatedSheets.push('Overview');

    // 2. Daily Report tab (all days, newest first)
    writeDailyReportSheet(ss, daily);
    updatedSheets.push('Daily Report');

    // 3. Monthly Report tab (all months combined)
    writeMonthlyReportSheet(ss, monthly);
    updatedSheets.push('Monthly Report');

    // 4. Printers tab
    writePrintersSheet(ss, printers, syncedAt);
    updatedSheets.push('Printers');

    // 5. Per-month report tabs (YYYY-MM), newest month right after core tabs
    const monthsSet = {};
    daily.forEach(r => {
      const m = String(r.date || '').slice(0, 7);
      if (/^\d{4}-\d{2}$/.test(m)) monthsSet[m] = true;
    });
    monthly.forEach(r => {
      const m = String(r.month || '');
      if (/^\d{4}-\d{2}$/.test(m)) monthsSet[m] = true;
    });
    const months = Object.keys(monthsSet).sort().reverse();
    months.forEach(monthKey => {
      writeSingleMonthSheet(
        ss,
        monthKey,
        daily.filter(r => String(r.date || '').slice(0, 7) === monthKey),
        monthly.filter(r => String(r.month || '') === monthKey)
      );
      updatedSheets.push(monthKey);
    });

    // Order managed tabs cleanly at the front without removing any user-created tabs
    const orderedNames = ['Overview', 'Daily Report', 'Monthly Report', 'Printers'].concat(months);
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
      updatedSheets: updatedSheets,
      dailyRows: daily.length,
      monthlyRows: monthly.length,
      months: months
    });
  } catch (err) {
    return jsonResponse({ ok: false, error: err && err.message ? String(err.message) : String(err) });
  } finally {
    lock.releaseLock();
  }
}

function writeOverviewSheet(ss, daily, monthly, printers, today, appVersion, syncedAt) {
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
    if (!byPrinter[pr]) byPrinter[pr] = { printed: 0, scanned: 0 };
    byPrinter[pr].printed += p;
    byPrinter[pr].scanned += s;
  });

  const rows = [
    ['Epson Printer Monitor — Live Report', '', '', '', ''],
    ['Last synced (UTC)', safeCell(syncedAt), '', 'App version', safeCell(appVersion)],
    ['Today', safeCell(today), '', 'Printers configured', printers.length],
    ['', '', '', '', ''],
    ['Metric', 'Printed pages', 'Scanned pages', 'Total pages', ''],
    ['Today total', todayPrinted, todayScanned, todayPrinted + todayScanned, ''],
    ['All-time total', totalPrinted, totalScanned, totalPrinted + totalScanned, ''],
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
  rows.push(['Printer Summary', 'Printed pages', 'Scanned pages', 'Total pages', '']);
  const printerKeys = Object.keys(byPrinter).sort();
  printerKeys.forEach(pr => {
    const item = byPrinter[pr];
    rows.push([safeCell(pr), item.printed, item.scanned, item.printed + item.scanned, '']);
  });

  sheet.getRange(1, 1, rows.length, 5).setValues(rows);

  // Styling
  sheet.getRange(1, 1, 1, 5).merge().setBackground(HEADER_BG).setFontColor(HEADER_FG).setFontSize(14).setFontWeight('bold');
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
  if (monthKeys.length > 0) {
    sheet.getRange(monthStartRow, 2, monthKeys.length, 4).setNumberFormat('#,##0');
  }
  if (printerKeys.length > 0) {
    sheet.getRange(printerHeaderRow + 1, 2, printerKeys.length, 3).setNumberFormat('#,##0');
  }
  sheet.setFrozenRows(1);
  sheet.autoResizeColumns(1, 5);
}

function writeDailyReportSheet(ss, daily) {
  const sheet = getOrResetSheet(ss, 'Daily Report');
  const header = ['Date', 'Printer', 'User', 'Printed pages', 'Scanned pages', 'Total pages'];
  const values = [header];
  const backgrounds = [[HEADER_BG, HEADER_BG, HEADER_BG, HEADER_BG, HEADER_BG, HEADER_BG]];

  for (let i = 0; i < daily.length; i++) {
    const r = daily[i];
    const printed = toInt(r.printed);
    const scanned = toInt(r.scanned);
    const total = printed + scanned;
    const baseBg = i % 2 === 1 ? ZEBRA_BG : '#FFFFFF';
    values.push([safeCell(r.date), safeCell(r.printer), safeCell(r.user), printed, scanned, total]);
    backgrounds.push([baseBg, baseBg, baseBg, usageColor(printed), usageColor(scanned), usageColor(total)]);
  }

  sheet.getRange(1, 1, values.length, 6).setValues(values);
  sheet.getRange(1, 1, values.length, 6).setBackgrounds(backgrounds);
  sheet.getRange(1, 1, 1, 6).setFontColor(HEADER_FG).setFontWeight('bold');
  if (daily.length > 0) {
    sheet.getRange(2, 4, daily.length, 3).setNumberFormat('#,##0');
  }
  sheet.setFrozenRows(1);
  sheet.getRange(1, 1, values.length, 6).createFilter();
  sheet.autoResizeColumns(1, 6);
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
      safeCell(r.month),
      safeCell(r.printer),
      safeCell(r.user),
      safeCell(r.activity),
      toInt(r.jobs),
      toInt(r.successful),
      toInt(r.canceled),
      printed,
      scanned,
      total
    ]);
    backgrounds.push([baseBg, baseBg, baseBg, baseBg, baseBg, baseBg, baseBg, usageColor(printed), usageColor(scanned), usageColor(total)]);
  }

  sheet.getRange(1, 1, values.length, 10).setValues(values);
  sheet.getRange(1, 1, values.length, 10).setBackgrounds(backgrounds);
  sheet.getRange(1, 1, 1, 10).setFontColor(HEADER_FG).setFontWeight('bold');
  if (monthly.length > 0) {
    sheet.getRange(2, 5, monthly.length, 6).setNumberFormat('#,##0');
  }
  sheet.setFrozenRows(1);
  sheet.getRange(1, 1, values.length, 10).createFilter();
  sheet.autoResizeColumns(1, 10);
}

function writePrintersSheet(ss, printers, syncedAt) {
  const sheet = getOrResetSheet(ss, 'Printers');
  const header = ['Name', 'Address', 'Queue Match', 'Web Config', 'Connection', 'Last Synced (UTC)'];
  const values = [header];
  const backgrounds = [header.map(() => HEADER_BG)];

  for (let i = 0; i < printers.length; i++) {
    const p = printers[i];
    const baseBg = i % 2 === 1 ? ZEBRA_BG : '#FFFFFF';
    const statusText = String(p.status || '');
    const statusBg = p.online === true ? '#DCF2DF' : p.online === false ? '#F4CCCC' : baseBg;
    values.push([
      safeCell(p.name),
      safeCell(p.address),
      safeCell(p.queueMatch),
      p.hasWebConfigPassword ? 'Configured' : 'Not set',
      safeCell(statusText),
      safeCell(syncedAt)
    ]);
    backgrounds.push([baseBg, baseBg, baseBg, baseBg, statusBg, baseBg]);
  }

  sheet.getRange(1, 1, values.length, 6).setValues(values);
  sheet.getRange(1, 1, values.length, 6).setBackgrounds(backgrounds);
  sheet.getRange(1, 1, 1, 6).setFontColor(HEADER_FG).setFontWeight('bold');
  sheet.setFrozenRows(1);
  sheet.autoResizeColumns(1, 6);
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
      safeCell(r.printer),
      safeCell(r.user),
      safeCell(r.activity),
      toInt(r.jobs),
      toInt(r.successful),
      toInt(r.canceled),
      p,
      s,
      p + s
    ]);
  });

  rows.push(['', '', '', '', '', '', '', '', '']);
  const dailyHeaderRow = rows.length + 1;
  rows.push(['Daily Breakdown', 'Printer', 'User', 'Printed pages', 'Scanned pages', 'Total pages', '', '', '']);
  const dailyStart = rows.length + 1;
  monthDaily.forEach(r => {
    const p = toInt(r.printed);
    const s = toInt(r.scanned);
    rows.push([safeCell(r.date), safeCell(r.printer), safeCell(r.user), p, s, p + s, '', '', '']);
  });

  sheet.getRange(1, 1, rows.length, 9).setValues(rows);
  sheet.getRange(1, 1, 1, 9).merge().setBackground(HEADER_BG).setFontColor(HEADER_FG).setFontSize(13).setFontWeight('bold');
  sheet.getRange(2, 1, 1, 6).setBackground(SUBHEADER_BG).setFontWeight('bold');
  sheet.getRange(4, 1, 1, 9).setBackground(HEADER_BG).setFontColor(HEADER_FG).setFontWeight('bold');
  sheet.getRange(dailyHeaderRow, 1, 1, 6).setBackground(HEADER_BG).setFontColor(HEADER_FG).setFontWeight('bold');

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
      return [base, base, base, usageColor(p), usageColor(s), usageColor(p + s)];
    });
    sheet.getRange(dailyStart, 1, monthDaily.length, 6).setBackgrounds(bgs);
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
