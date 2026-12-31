// Prüft den Updater gegen einen lokalen Testserver. Aufruf: node tests/updater-test.js
// Baut dafür eigene Testfassungen (Schalter TESTBAU, ohne Administratorrechte) in einem Temp-Ordner.
// Die Firewall und die fertige Netzschalter.exe bleiben unberührt.
const fs = require('fs'), os = require('os'), path = require('path'), http = require('http'), crypto = require('crypto');
const { execFileSync, spawn } = require('child_process');
const quelle = path.join(__dirname, '..'), basis = fs.mkdtempSync(path.join(os.tmpdir(), 'netzschalter-test-'));
const csc = path.join(process.env.WINDIR, 'Microsoft.NET/Framework64/v4.0.30319/csc.exe');
const warte = ms => new Promise(r => setTimeout(r, ms));
const summe = b => crypto.createHash('sha256').update(b).digest('hex');

fs.writeFileSync(path.join(basis, 'test.manifest'), fs.readFileSync(path.join(quelle, 'app.manifest'), 'utf8').replace('requireAdministrator', 'asInvoker'));
function bauen(version, ...schalter) {
  const ziel = path.join(basis, `${version}-${schalter.join('') || 'gut'}.exe`), v = ziel + '.cs';
  fs.writeFileSync(v, fs.readFileSync(path.join(quelle, 'Version.cs'), 'utf8').replace(/Nummer = "[^"]+"/, `Nummer = "${version}"`));
  execFileSync(csc, ['/nologo', '/target:winexe', '/platform:x64', '/codepage:65001', '/nowarn:162', '/define:' + ['TESTBAU', ...schalter].join(';'), '/out:' + ziel,
    '/win32manifest:' + path.join(basis, 'test.manifest'), '/r:Microsoft.CSharp.dll,System.Core.dll,System.Drawing.dll,System.Windows.Forms.dll,System.Web.Extensions.dll',
    v, ...['App.cs', 'Updater.cs', 'Suche.cs', 'Verkehr.cs', 'Firewall.cs'].map(f => path.join(quelle, f))]);
  return fs.readFileSync(ziel);
}

const alt = bauen('1.9.0'), neu = bauen('1.10.0');   // 1.10 > 1.9: als Text verglichen wäre es umgekehrt
const A = summe(alt), N = summe(neu);
const datei = { neu, aelter: bauen('1.8.0'), nochneuer: bauen('1.11.0'), selbsttest: bauen('1.10.0', 'KAPUTT_SELBSTTEST'), ausnahme: bauen('1.10.0', 'KAPUTT_AUSNAHME'), absturz: bauen('1.10.0', 'KAPUTT_ABSTURZ'), muell: Buffer.alloc(50000, 7) };

// Jeder Fall bekommt seinen eigenen Pfad auf dem Server: /<Fall>/latest und /<Fall>/download/<Tag>/<Datei>
const faelle = {}, anfragen = [];
const server = http.createServer((q, a) => {
  const [, fall, art, , name] = q.url.split('/'), f = faelle[fall];
  anfragen.push({ fall, url: q.url, agent: q.headers['user-agent'], kopf: Object.keys(q.headers).sort().join(',') });
  if (!f) { a.writeHead(404); return a.end(); }
  if (art === 'latest') {
    if (f.api) { a.writeHead(f.api); return a.end('{}'); }
    return a.end(JSON.stringify({ tag_name: f.tag, prerelease: !!f.vorab, draft: false, assets: (f.namen || ['Netzschalter.exe', 'SHA256SUMS']).map(name => ({ name })) }));
  }
  if (name === 'SHA256SUMS') return a.end(f.summen !== undefined ? f.summen : `${summe(f.inhalt)}  Netzschalter.exe\n`);
  if (f.umleitung) { a.writeHead(302, { location: f.umleitung }); return a.end(); }
  if (f.abbruch) { a.writeHead(200, { 'content-length': f.inhalt.length }); a.write(f.inhalt.subarray(0, 30000)); return setTimeout(() => q.socket.destroy(), 100); }
  if (f.riesig) { a.writeHead(200, { 'content-length': 30 << 20 }); return a.end(); }
  a.end(f.inhalt);
});

function einrichten(name, fall) {
  faelle[name] = fall;
  const ordner = path.join(basis, 'lauf ' + name);
  fs.mkdirSync(path.join(ordner, 'daten'), { recursive: true });
  fs.writeFileSync(path.join(ordner, 'Netzschalter.exe'), alt);
  fs.writeFileSync(path.join(ordner, 'daten', 'wichtig.txt'), 'nicht anfassen');
  fs.writeFileSync(path.join(ordner, 'eigene.ini'), 'x=1');
  const u = path.join(ordner, 'Netzschalter-Update'), log = path.join(ordner, 'log.txt');
  return {
    name, ordner, exe: path.join(ordner, 'Netzschalter.exe'), u,
    ist() { return summe(fs.readFileSync(this.exe)); },
    da: f => fs.existsSync(path.join(u, f)), lies: f => { try { return fs.readFileSync(path.join(u, f), 'utf8'); } catch { return ''; } },
    log: () => { try { return fs.readFileSync(log, 'utf8'); } catch { return ''; } },
    starten(env = {}) {
      return spawn(this.exe, [], { env: { ...process.env, NS_TESTSERVER: `${fall.server || 'http://127.0.0.1:' + server.address().port}/${name}`, NS_LOG: log, NS_ENDE_MS: '6000', ...env }, stdio: 'ignore' });
    },
    async lauf(env) { const p = this.starten(env); await new Promise(r => p.on('exit', r)); await this.ruhe(); },
    // Prozesse, die das Programm selbst neu gestartet hat, beenden sich über NS_ENDE_MS
    async ruhe() {
      const lebt = pid => { try { process.kill(pid, 0); return true; } catch (e) { return e.code === 'EPERM'; } };
      for (let i = 0, still = 0; i < 200; i++) {
        await warte(200);
        still = [...this.log().matchAll(/ pid (\d+)/g)].some(m => lebt(+m[1])) ? 0 : still + 1;
        if (still === 8) return;
      }
      throw new Error('Programm endet nicht');
    },
    nutzerdatenHeil: () => fs.readFileSync(path.join(ordner, 'daten', 'wichtig.txt'), 'utf8') === 'nicht anfassen' && fs.readFileSync(path.join(ordner, 'eigene.ini'), 'utf8') === 'x=1'
  };
}

let fehler = 0, zahl = 0;
const ok = (fall, text, gut, mehr) => { zahl++; if (!gut) fehler++; console.log(`${gut ? 'OK    ' : 'FEHLER'} ${fall.name.padEnd(14)} ${text}${gut ? '' : '\n' + (mehr || fall.log())}`); };
const tests = [];
const test = (name, fall, tun) => tests.push(async () => { const f = einrichten(name, fall); await tun(f); await f.ruhe(); ok(f, 'Nutzerdaten unverändert', f.nutzerdatenHeil()); });
const unveraendert = (name, fall, grund) => test(name, fall, async f => {
  await f.lauf();
  ok(f, 'alte Version bleibt: ' + grund.source, f.ist() === A && grund.test(f.log()) && !f.da('neu.exe') && !f.da('bereit.txt') && !f.da('pruefung.exe'));
});

test('beenden', { tag: 'v1.10.0', inhalt: neu }, async f => {
  const p = f.starten(); let mitten = false;
  p.on('exit', () => p.weg = true);
  while (!p.weg) { if (f.da('bereit.txt') && f.ist() === A) mitten = true; await warte(100); }
  ok(f, 'während der Arbeit nur bereitgelegt, nicht ersetzt', mitten);
  ok(f, 'beim Beenden eingespielt, alte aufgehoben', f.ist() === N && summe(fs.readFileSync(path.join(f.u, 'alt.exe'))) === A && !f.da('neu.exe'));
  await f.lauf();
  ok(f, 'nächster Start bestätigt die neue Version', /1\.10\.0 bestaetigt 1\.10\.0/.test(f.log()) && !f.da('probe.txt') && f.ist() === N);
  ok(f, 'danach aktuell', /1\.10\.0 status Netzschalter ist aktuell/.test(f.log()));
});
test('jetzt', { tag: 'v1.10.0', inhalt: neu }, async f => {
  await f.lauf({ NS_JETZT: '1', NS_ENDE_MS: '9000' }); await f.ruhe();
  ok(f, 'Knopf: eingespielt und neue Version von selbst gestartet', f.ist() === N && /1\.10\.0 bestaetigt/.test(f.log()));
});
unveraendert('gleich', { tag: 'v1.9.0', inhalt: alt }, /ist aktuell/);
unveraendert('aelter', { tag: 'v1.8.0', inhalt: datei.aelter }, /ist aktuell/);
unveraendert('vorab', { tag: 'v1.10.0', vorab: true, inhalt: neu }, /ist aktuell/);
unveraendert('beta', { tag: 'v1.10.0-beta', inhalt: neu }, /ist aktuell/);
unveraendert('summe-falsch', { tag: 'v1.10.0', inhalt: neu, summen: '0'.repeat(64) + '  Netzschalter.exe\n' }, /Prüfsumme stimmt nicht/);
unveraendert('summe-fehlt', { tag: 'v1.10.0', inhalt: neu, summen: N + '  Anderes.exe\n' }, /fehlt die Prüfsumme/);
unveraendert('ohne-summen', { tag: 'v1.10.0', inhalt: neu, namen: ['Netzschalter.exe'] }, /unvollständig/);
unveraendert('abgebrochen', { tag: 'v1.10.0', inhalt: neu, abbruch: true }, /abgebrochen|Keine Verbindung|nicht geklappt/);
unveraendert('riesig', { tag: 'v1.10.0', inhalt: neu, riesig: true }, /unerwartet groß/);
unveraendert('umleitung', { tag: 'v1.10.0', inhalt: neu, umleitung: 'http://example.com/Netzschalter.exe' }, /Unerwartete Download-Adresse/);
unveraendert('offline', { tag: 'v1.10.0', inhalt: neu, server: 'http://127.0.0.1:9' }, /Keine Verbindung/);
unveraendert('server-fehler', { api: 503 }, /antwortet gerade nicht/);
unveraendert('kein-release', { api: 404 }, /noch keine Veröffentlichung/);
unveraendert('falsche-nummer', { tag: 'v1.10.0', inhalt: datei.nochneuer }, /nicht Version 1\.10\.0/);
unveraendert('muell', { tag: 'v1.10.0', inhalt: datei.muell }, /nicht Version 1\.10\.0/);
test('selbsttest', { tag: 'v1.10.0', inhalt: datei.selbsttest }, async f => {
  await f.lauf(); await f.lauf();
  ok(f, 'startet nicht: gar nicht erst eingespielt', f.ist() === A && f.lies('gescheitert.txt') === '1.10.0');
  ok(f, 'nur einmal geladen', anfragen.filter(q => q.fall === f.name && q.url.endsWith('.exe')).length === 1);
});
for (const art of ['ausnahme', 'absturz']) {
  test(art + '-jetzt', { tag: 'v1.10.0', inhalt: datei[art] }, async f => {
    await f.lauf({ NS_JETZT: '1', NS_ENDE_MS: '9000' }); await f.ruhe();
    ok(f, 'neue scheitert: alte ist zurück und läuft wieder', f.ist() === A && /zurueck von 1\.10\.0/.test(f.log()) && f.log().split('1.9.0 status Suche').length === 3);
    await f.lauf({ NS_JETZT: '1' });
    ok(f, 'wird nicht noch einmal versucht', f.ist() === A && /wird ausgelassen/.test(f.log()) && anfragen.filter(q => q.fall === f.name && q.url.endsWith('.exe')).length === 1);
    f.name && (faelle[f.name] = { tag: 'v1.11.0', inhalt: datei.nochneuer });
    await f.lauf();
    ok(f, 'eine noch neuere Version kommt trotzdem', f.ist() === summe(datei.nochneuer));
  });
  test(art + '-ende', { tag: 'v1.10.0', inhalt: datei[art] }, async f => {
    await f.lauf(); await f.lauf(); if (art === 'absturz') await f.lauf(); await f.ruhe();
    ok(f, 'beim Beenden eingespielt, scheitert beim Start: alte ist zurück', f.ist() === A && f.lies('gescheitert.txt') === '1.10.0' && /zurueck von/.test(f.log()));
  });
}
for (const wo of ['vor', 'nach'])
  test('strom-' + wo, { tag: 'v1.10.0', inhalt: neu }, async f => {
    await f.lauf({ NS_ABBRUCH: wo });
    ok(f, `Abbruch ${wo} dem Ersetzen: vollständiges Programm da`, f.ist() === (wo === 'vor' ? A : N));
    await f.lauf(); await f.ruhe(); await f.lauf(); await f.ruhe();
    ok(f, 'danach geht es normal weiter', f.ist() === N && /1\.10\.0 bestaetigt/.test(f.log()) && !f.da('probe.txt') && !f.da('bereit.txt'));
  });
test('zwei-fenster', { tag: 'v1.10.0', inhalt: neu }, async f => {
  const lang = f.starten({ NS_ENDE_MS: '11000' }); await warte(300);
  const kurz = f.starten({ NS_ENDE_MS: '4500' }); await new Promise(r => kurz.on('exit', r));
  ok(f, 'erstes Fenster zu: noch nichts ersetzt', f.ist() === A && lang.exitCode === null);
  await new Promise(r => lang.on('exit', r));
  ok(f, 'letztes Fenster zu: eingespielt', f.ist() === N);
  ok(f, 'nur einmal geladen', anfragen.filter(q => q.fall === f.name && q.url.endsWith('.exe')).length === 1);
});
test('automatik-aus', { tag: 'v1.10.0', inhalt: neu }, async f => {
  fs.mkdirSync(f.u); fs.writeFileSync(path.join(f.u, 'automatik-aus.txt'), '1');
  await f.lauf();
  ok(f, 'sucht nicht und ändert nichts', f.ist() === A && !anfragen.some(q => q.fall === f.name) && f.da('automatik-aus.txt'));
});
test('beschaedigt', { tag: 'v1.10.0', inhalt: neu }, async f => {
  fs.mkdirSync(f.u); fs.writeFileSync(path.join(f.u, 'neu.exe'), datei.muell); fs.writeFileSync(path.join(f.u, 'bereit.txt'), '1.10.0 ' + N);
  await f.lauf({ NS_TESTSERVER: 'http://127.0.0.1:9/x' });
  ok(f, 'bereitgelegte Datei nachträglich verändert: verworfen', f.ist() === A && !f.da('neu.exe'));
});

server.listen(0, '127.0.0.1', async () => {
  const beginn = Date.now(), laeufer = async () => { for (let t; t = tests.shift();) try { await t(); } catch (e) { fehler++; console.log('FEHLER ' + e.stack); } };
  await Promise.all(Array.from({ length: 8 }, laeufer));
  const f = { name: 'datenschutz', log: () => JSON.stringify(anfragen[0]) };
  ok(f, 'Anfragen enthalten nur Programmname und Version', anfragen.every(q => /^Netzschalter\/1\.\d+\.0$/.test(q.agent) && /^accept,(connection,)?host,user-agent$/.test(q.kopf)));
  console.log(`\n${zahl - fehler} von ${zahl} bestanden, ${Math.round((Date.now() - beginn) / 1000)} s`);
  server.close();
  try { fs.rmSync(basis, { recursive: true, force: true, maxRetries: 5, retryDelay: 300 }); } catch { console.log('Testordner bleibt liegen: ' + basis); }
  process.exit(fehler ? 1 : 0);
});
