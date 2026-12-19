(() => {
  const root = document.documentElement;

  const themeBtn = document.querySelector('.theme-toggle');
  const lightMq = matchMedia('(prefers-color-scheme: light)');
  const getTheme = () => root.dataset.theme || (lightMq.matches ? 'light' : 'dark');
  const syncThemeLabel = () => {
    if (!themeBtn) return;
    themeBtn.setAttribute(
      'aria-label',
      getTheme() === 'dark' ? 'Switch to light theme' : 'Switch to dark theme'
    );
  };
  if (themeBtn) {
    themeBtn.hidden = false;
    syncThemeLabel();
    lightMq.addEventListener('change', syncThemeLabel);
    themeBtn.addEventListener('click', () => {
      const next = getTheme() === 'dark' ? 'light' : 'dark';
      root.dataset.theme = next;
      try { localStorage.setItem('theme', next); } catch (e) {}
      syncThemeLabel();
    });
  }

  /* Mobile menu drawer */
  const menuBtn = document.querySelector('.menu-toggle');
  const mobileNav = document.getElementById('mobile-nav');
  const setMenuOpen = (open) => {
    if (!menuBtn || !mobileNav) return;
    menuBtn.setAttribute('aria-expanded', String(open));
    menuBtn.setAttribute('aria-label', open ? 'Close menu' : 'Open menu');
    mobileNav.hidden = !open;
    document.body.style.overflow = open ? 'hidden' : '';
  };
  if (menuBtn && mobileNav) {
    menuBtn.addEventListener('click', () => {
      setMenuOpen(menuBtn.getAttribute('aria-expanded') !== 'true');
    });
    mobileNav.querySelectorAll('a').forEach((a) => {
      a.addEventListener('click', () => setMenuOpen(false));
    });
    document.addEventListener('keydown', (e) => {
      if (e.key === 'Escape' && !mobileNav.hidden) {
        setMenuOpen(false);
        menuBtn.focus();
      }
    });
    matchMedia('(min-width: 64rem)').addEventListener('change', (e) => {
      if (e.matches && !mobileNav.hidden) setMenuOpen(false);
    });
  }

  /* Active section marker in desktop nav */
  const navLinks = Array.from(document.querySelectorAll('.nav-links a[href^="#"]'));
  const navTargets = navLinks
    .map((a) => ({ a, el: document.querySelector(a.getAttribute('href')) }))
    .filter((item) => item.el);
  const heroEl = document.getElementById('top');
  if (navTargets.length && 'IntersectionObserver' in window) {
    const navIo = new IntersectionObserver((entries) => {
      for (const e of entries) {
        if (!e.isIntersecting) continue;
        if (e.target === heroEl) {
          navTargets.forEach(({ a }) => a.removeAttribute('aria-current'));
          continue;
        }
        navTargets.forEach(({ a, el }) => {
          if (el === e.target) a.setAttribute('aria-current', 'location');
          else a.removeAttribute('aria-current');
        });
      }
    }, { rootMargin: '-30% 0px -55% 0px' });
    if (heroEl) navIo.observe(heroEl);
    navTargets.forEach(({ el }) => navIo.observe(el));
  }

  const copyText = async (text, btn) => {
    try {
      await navigator.clipboard.writeText(text);
    } catch {
      const ta = document.createElement('textarea');
      ta.value = text;
      ta.style.position = 'fixed';
      ta.style.opacity = '0';
      document.body.appendChild(ta);
      ta.select();
      document.execCommand('copy');
      ta.remove();
    }
    const prev = btn.textContent;
    btn.dataset.copied = 'true';
    btn.textContent = 'Copied';
    clearTimeout(btn._copyTimer);
    btn._copyTimer = setTimeout(() => {
      btn.dataset.copied = 'false';
      btn.textContent = prev || 'Copy';
    }, 1500);
  };

  const pkgCommands = {
    core: 'dotnet add package Madelene.Core --prerelease',
    mongo: 'dotnet add package Madelene.Mongo --prerelease',
  };
  const installCmdEl = document.getElementById('install-cmd');
  const installCopyBtn = document.querySelector('[data-copy-target="#install-cmd"]');
  document.querySelectorAll('.install-tab').forEach((btn) => {
    btn.addEventListener('click', () => {
      const cmd = pkgCommands[btn.dataset.pkg];
      if (!cmd || !installCmdEl) return;
      document.querySelectorAll('.install-tab').forEach((b) =>
        b.setAttribute('aria-pressed', String(b === btn))
      );
      installCmdEl.innerHTML = `<span class="prompt">$</span>${cmd}`;
      if (installCopyBtn) installCopyBtn.dataset.copyText = cmd;
    });
  });
  if (installCopyBtn) {
    installCopyBtn.addEventListener('click', () => {
      copyText(installCopyBtn.dataset.copyText || pkgCommands.core, installCopyBtn);
    });
  }

  const daysGrid = document.getElementById('days-grid');
  const dayCells = [];
  if (daysGrid) {
    const frag = document.createDocumentFragment();
    for (let i = 0; i < 100; i++) {
      const cell = document.createElement('i');
      cell.className = 'day-cell';
      frag.appendChild(cell);
      dayCells.push(cell);
    }
    daysGrid.appendChild(frag);
  }

  const plannerFilters = [
    {
      match100m: '100%', match1b: '100%',
      activeStart: 0, activeEnd: 99,
      fill: 1.0,
      strategy100m: 'IVF probe (100 segments)',
      strategy1b: 'IVF probe (100 segments)',
      m100: { t: ['0.887', '34.5', 'ms', '7.50', 'M'], i: ['0.896', '24.4', 'ms', '2.37', 'M'] },
      b1:   { t: ['0.802', '430',  'ms', '5.4',  's'], i: ['0.861', '446',  'ms', '5.5',  's'] },
    },
    {
      match100m: '2.9%', match1b: '2.95%',
      activeStart: 0, activeEnd: 99,
      fill: 0.44,
      strategy100m: 'Bitset scan (100 segments)',
      strategy1b: 'IVF + bitset (100 segments)',
      m100: { t: ['0.953', '46.3', 'ms', '2.99', 'M'], i: ['0.952', '46.1', 'ms', '2.99', 'M'] },
      b1:   { t: ['0.824', '96',   'ms', '265',  'ms'], i: ['0.950', '252',  'ms', '5.9',  's'] },
    },
    {
      match100m: '0.50%', match1b: '0.50%',
      activeStart: 0, activeEnd: 99,
      fill: 0.27,
      strategy100m: 'Bitset scan (100 segments)',
      strategy1b: 'Bitset scan (100 segments)',
      m100: { t: ['0.947', '19.2', 'ms', '512',  'k'], i: ['0.969', '25.2', 'ms', '512',  'k'] },
      b1:   { t: ['0.966', '106',  'ms', '319',  'ms'], i: ['0.968', '106',  'ms', '352',  'ms'] },
    },
    {
      match100m: '0.010%', match1b: '0.010%',
      activeStart: 0, activeEnd: 99,
      fill: 0.11,
      strategy100m: 'Narrow bitset (100 segments)',
      strategy1b: 'Narrow bitset (100 segments)',
      m100: { t: ['0.949', '10.6', 'ms', '10',   'k'], i: ['0.963', '7.1',  'ms', '10',   'k'] },
      b1:   { t: ['0.958', '36',   'ms', '208',  'ms'], i: ['0.966', '37',   'ms', '239',  'ms'] },
    },
    {
      match100m: '1.3%', match1b: '1.26%',
      activeStart: 0, activeEnd: 99,
      fill: 0.35,
      strategy100m: 'Multikey bitset (100 segments)',
      strategy1b: 'IVF + bitset (100 segments)',
      m100: { t: ['0.957', '25.7', 'ms', '1.28', 'M'], i: ['0.962', '25.8', 'ms', '1.28', 'M'] },
      b1:   { t: ['0.786', '82',   'ms', '366',  'ms'], i: ['0.943', '111',  'ms', '429',  'ms'] },
    },
    {
      match100m: '20%', match1b: '20%',
      activeStart: 80, activeEnd: 99,
      fill: 0.88,
      strategy100m: 'Time-pruned (20 segments)',
      strategy1b: 'Time-pruned (20 segments)',
      m100: { t: ['0.940', '14.6', 'ms', '2.67', 'M'], i: ['0.930', '10.3', 'ms', '579',  'k'] },
      b1:   { t: ['0.877', '51',   'ms', '187',  'ms'], i: ['0.902', '44',   'ms', '167',  'ms'] },
    },
    {
      match100m: '0.025%', match1b: '0.025%',
      activeStart: 50, activeEnd: 54,
      fill: 0.27,
      strategy100m: 'Time-pruned + bitset (5 segments)',
      strategy1b: 'Time-pruned + bitset (5 segments)',
      m100: { t: ['0.979', '4.0',  'ms', '25',   'k'], i: ['0.993', '4.0',  'ms', '25',   'k'] },
      b1:   { t: ['0.962', '34',   'ms', '62',   'ms'], i: ['0.980', '35',   'ms', '93',   'ms'] },
    },
  ];

  let activeScale = '100m';
  let activeFilter = 0;

  const plannerHeading = document.getElementById('planner-heading');
  const footprintDiskLabel = document.getElementById('footprint-disk-label');
  const footprintRam = document.getElementById('footprint-ram');
  const plannerStrategy = document.getElementById('planner-strategy');
  const legSearched = document.getElementById('leg-searched');
  const legPruned = document.getElementById('leg-pruned');
  const legMatch = document.getElementById('leg-match');
  const plannerThirdHead = document.getElementById('planner-third-head');
  const tRecall = document.getElementById('t-recall');
  const tP50 = document.getElementById('t-p50');
  const tThird = document.getElementById('t-third');
  const iRecall = document.getElementById('i-recall');
  const iP50 = document.getElementById('i-p50');
  const iThird = document.getElementById('i-third');
  const plannerFootnote = document.getElementById('planner-footnote');

  const renderPlanner = () => {
    const f = plannerFilters[activeFilter];
    const is1b = activeScale === '1b';
    const data = is1b ? f.b1 : f.m100;
    const searchedCount = f.activeEnd - f.activeStart + 1;

    if (plannerHeading) {
      plannerHeading.textContent = is1b
        ? '1.01B CLIP vectors in 100 daily segments'
        : '101.5M CLIP vectors in 100 daily segments';
    }
    if (footprintDiskLabel) {
      footprintDiskLabel.innerHTML = is1b
        ? 'On disk: <strong>931.6 GB (14× RAM)</strong>'
        : 'On disk: <strong>94 GB (1.5× RAM)</strong>';
    }
    if (footprintRam) footprintRam.style.width = is1b ? '6.9%' : '68%';
    if (plannerStrategy) plannerStrategy.textContent = is1b ? f.strategy1b : f.strategy100m;
    if (legSearched) legSearched.textContent = String(searchedCount);
    if (legPruned) legPruned.textContent = String(100 - searchedCount);
    if (legMatch) legMatch.textContent = is1b ? f.match1b : f.match100m;
    if (plannerThirdHead) plannerThirdHead.textContent = is1b ? 'p99' : 'Rows scored';

    for (let i = 0; i < dayCells.length; i++) {
      const cell = dayCells[i];
      const active = i >= f.activeStart && i <= f.activeEnd;
      cell.classList.toggle('is-pruned', !active);
      cell.style.setProperty('--cell-fill', active ? String(f.fill) : '0');
    }

    if (tRecall) tRecall.textContent = data.t[0];
    if (tP50) tP50.innerHTML = `${data.t[1]}<small>${data.t[2]}</small>`;
    if (tThird) tThird.innerHTML = `${data.t[3]}<small>${data.t[4]}</small>`;

    if (iRecall) iRecall.textContent = data.i[0];
    if (iP50) iP50.innerHTML = `${data.i[1]}<small>${data.i[2]}</small>`;
    if (iThird) iThird.innerHTML = `${data.i[3]}<small>${data.i[4]}</small>`;

    if (plannerFootnote) {
      plannerFootnote.innerHTML = is1b
        ? '1.0B run at default settings (<code>probeDistanceRatio</code> 0, <code>flatScanFraction</code> 0, warm cache). Tenant-only p99 is over 5 s for both.'
        : '100M run at <code>probeDistanceRatio</code> 0.1 (integer scan, warm cache). At the default, 0, tenant-only text recall is 0.733 (26.0 ms).';
    }
  };

  document.querySelectorAll('.scale-btn').forEach((btn) => {
    btn.addEventListener('click', () => {
      activeScale = btn.dataset.scale;
      document.querySelectorAll('.scale-btn').forEach((b) =>
        b.setAttribute('aria-pressed', String(b === btn))
      );
      renderPlanner();
    });
  });

  document.querySelectorAll('.filter-chip').forEach((btn) => {
    btn.addEventListener('click', () => {
      activeFilter = Number(btn.dataset.filter);
      document.querySelectorAll('.filter-chip').forEach((b) =>
        b.setAttribute('aria-pressed', String(b === btn))
      );
      renderPlanner();
    });
  });
  renderPlanner();

  const byteCard = document.getElementById('byte-card');
  const byteIoBadge = document.getElementById('byte-io-badge');
  const byteCaption = document.getElementById('byte-caption');
  const stepEls = document.querySelectorAll('.query-step');

  const stepDetails = {
    '0': {
      badge: 'All columns',
      caption: 'Select a step or column to isolate what is read. 773 of the 925 bytes are int8 vectors used only for rescoring.',
    },
    '1': {
      badge: 'Time column (8 B)',
      caption: 'Daily segments outside the query window are skipped unread. Boundary segments read only the 8-byte timestamp column.',
    },
    'ids': {
      badge: 'Id, hash, bloom (30 B)',
      caption: 'Stores the document <code>_id</code>, hash, and bloom filter for upserts, deletes, and returning matched ids.',
    },
    '2': {
      badge: 'Posting lists (8 B)',
      caption: 'Posting lists per filter value evaluate operators like <code>$and</code>, <code>$or</code>, <code>$not</code>, and multikey arrays into a row bitset.',
    },
    '3': {
      badge: '1-bit code, IVF (106 B)',
      caption: '96-byte RaBitQ 1-bit codes plus IVF lists score matching rows (narrow filters) or the nearest lists (broad filters).',
    },
    '4': {
      badge: 'int8 vector (773 B)',
      caption: '83.6% of the index on disk, read only for the ~1,000 candidates that reach rescoring.',
    },
  };

  let lockedStep = null;
  const setByteStep = (step, isManual = false) => {
    if (!byteCard) return;
    if (isManual) lockedStep = lockedStep === step ? null : step;
    const target = lockedStep || step || '0';
    byteCard.dataset.step = target;
    const info = stepDetails[target] || stepDetails['0'];
    if (byteIoBadge) byteIoBadge.textContent = info.badge;
    if (byteCaption) byteCaption.innerHTML = info.caption;
    stepEls.forEach((el) => {
      el.classList.toggle('is-active', el.dataset.step === target);
    });
  };

  stepEls.forEach((el) => {
    const activate = () => setByteStep(el.dataset.step, true);
    el.addEventListener('click', activate);
    el.addEventListener('keydown', (e) => {
      if (e.key === 'Enter' || e.key === ' ') {
        e.preventDefault();
        activate();
      }
    });
  });

  document.querySelectorAll('[data-select-step]').forEach((btn) => {
    btn.addEventListener('click', () => setByteStep(btn.dataset.selectStep, true));
  });

  document.querySelectorAll('.byte-map .part').forEach((part) => {
    part.addEventListener('click', () => setByteStep(part.dataset.part, true));
  });

  if (byteCard && 'IntersectionObserver' in window) {
    const stepObserver = new IntersectionObserver((entries) => {
      if (lockedStep) return;
      for (const e of entries) {
        if (e.isIntersecting) setByteStep(e.target.dataset.step, false);
      }
    }, { rootMargin: '-40% 0px -45% 0px' });
    stepEls.forEach((s) => stepObserver.observe(s));
  }

  const benchTabs = document.querySelectorAll('.bench-bar [role="tab"]');
  const benchPanels = document.querySelectorAll('.bench-panel');
  benchTabs.forEach((tab) => {
    tab.addEventListener('click', () => {
      const targetId = tab.getAttribute('aria-controls');
      benchTabs.forEach((t) => t.setAttribute('aria-selected', String(t === tab)));
      benchPanels.forEach((p) => { p.hidden = p.id !== targetId; });
    });
  });

  const rows100m = {
    '0': {
      desc: 'Default <code>probeDistanceRatio</code> 0. Broad text-to-image filters lose recall because IVF centroids are trained on image vectors.',
      rows: [
        ['Tenant only', '100%', 0.733, '26.0 ms', '33 ms', 0.895, '27.2 ms', '63 ms'],
        ['+ busiest source', '2.9%', 0.952, '44.8 ms', '86 ms', 0.952, '49.2 ms', '111 ms'],
        ['+ mid source', '0.50%', 0.949, '16.7 ms', '32 ms', 0.972, '18.0 ms', '55 ms'],
        ['+ 2 tags (AND)', '0.010%', 0.949, '3.4 ms', '19 ms', 0.962, '6.6 ms', '46 ms'],
        ['+ tag OR, NOT', '1.3%', 0.956, '27.0 ms', '44 ms', 0.964, '27.6 ms', '64 ms'],
        ['+ last 20% of time', '20%', 0.824, '11.3 ms', '22 ms', 0.929, '11.2 ms', '50 ms'],
        ['+ mid source, 5% of time', '0.025%', 0.979, '4.0 ms', '6 ms', 0.992, '4.5 ms', '7 ms'],
      ],
    },
    '0.1': {
      desc: '<code>probeDistanceRatio</code> 0.1 with integer scan. Recovers broad text-to-image recall at the cost of extra latency.',
      rows: [
        ['Tenant only', '100%', 0.887, '34.5 ms', '59 ms', 0.896, '24.4 ms', '51 ms'],
        ['+ busiest source', '2.9%', 0.953, '46.3 ms', '82 ms', 0.952, '46.1 ms', '95 ms'],
        ['+ mid source', '0.50%', 0.947, '19.2 ms', '57 ms', 0.969, '25.2 ms', '49 ms'],
        ['+ 2 tags (AND)', '0.010%', 0.949, '10.6 ms', '40 ms', 0.963, '7.1 ms', '55 ms'],
        ['+ tag OR, NOT', '1.3%', 0.957, '25.7 ms', '68 ms', 0.962, '25.8 ms', '59 ms'],
        ['+ last 20% of time', '20%', 0.940, '14.6 ms', '34 ms', 0.930, '10.3 ms', '41 ms'],
        ['+ mid source, 5% of time', '0.025%', 0.979, '4.0 ms', '7 ms', 0.993, '4.0 ms', '7 ms'],
      ],
    },
  };

  const tbody100m = document.getElementById('tbody-100m');
  const ratioDesc = document.getElementById('ratio-desc');
  document.querySelectorAll('.ratio-switch button').forEach((btn) => {
    btn.addEventListener('click', () => {
      const cfg = rows100m[btn.dataset.ratio];
      if (!cfg || !tbody100m) return;
      document.querySelectorAll('.ratio-switch button').forEach((b) =>
        b.setAttribute('aria-pressed', String(b === btn))
      );
      if (ratioDesc) ratioDesc.innerHTML = cfg.desc;
      tbody100m.innerHTML = cfg.rows.map(([name, sel, tr, tp50, tp99, ir, ip50, ip99]) => {
        const tLow = tr < 0.85 ? ' recall-bar--low' : '';
        const iLow = ir < 0.85 ? ' recall-bar--low' : '';
        return `<tr>
          <th>${name} <span class="sel">${sel}</span></th>
          <td class="group-div"><span class="recall-cell"><span class="recall-bar${tLow}"><i style="--r:${tr.toFixed(3)}"></i></span>${tr.toFixed(3)}</span></td>
          <td>${tp50}</td>
          <td class="dim">${tp99}</td>
          <td class="group-div"><span class="recall-cell"><span class="recall-bar${iLow}"><i style="--r:${ir.toFixed(3)}"></i></span>${ir.toFixed(3)}</span></td>
          <td>${ip50}</td>
          <td class="dim">${ip99}</td>
        </tr>`;
      }).join('');
    });
  });

  const codeSnippets = {
    rewrite: {
      plain: `try
{
    var rewritten = MongoVectorSearch.RewritePipeline(
        engine, pipeline, out var stats);

    var docs = await collection
        .Aggregate<BsonDocument>(rewritten)
        .ToListAsync(ct);
}
catch (FilterNotSupportedException)
{
    // run the original pipeline on MongoDB
    var docs = await collection
        .Aggregate<BsonDocument>(pipeline)
        .ToListAsync(ct);
}`,
      html: `<span class="tok-kw">try</span>
{
    <span class="tok-kw">var</span> rewritten = <span class="tok-typ">MongoVectorSearch</span>.RewritePipeline(
        engine, pipeline, <span class="tok-kw">out var</span> stats);

    <span class="tok-kw">var</span> docs = <span class="tok-kw">await</span> collection
        .Aggregate&lt;<span class="tok-typ">BsonDocument</span>&gt;(rewritten)
        .ToListAsync(ct);
}
<span class="tok-kw">catch</span> (<span class="tok-typ">FilterNotSupportedException</span>)
{
    <span class="tok-com">// run the original pipeline on MongoDB</span>
    <span class="tok-kw">var</span> docs = <span class="tok-kw">await</span> collection
        .Aggregate&lt;<span class="tok-typ">BsonDocument</span>&gt;(pipeline)
        .ToListAsync(ct);
}`,
    },
    sync: {
      plain: `using var engine = new MadeleneEngine(@"D:\\madelene");

var sync = new MongoIndexSync(
    engine,
    db.GetCollection<BsonDocument>("items"),
    definition);

// initial scan, then change stream with resume-token checkpoints
await sync.RunAsync(stoppingToken);`,
      html: `<span class="tok-kw">using var</span> engine = <span class="tok-kw">new</span> <span class="tok-typ">MadeleneEngine</span>(<span class="tok-str">@"D:\\madelene"</span>);

<span class="tok-kw">var</span> sync = <span class="tok-kw">new</span> <span class="tok-typ">MongoIndexSync</span>(
    engine,
    db.GetCollection&lt;<span class="tok-typ">BsonDocument</span>&gt;(<span class="tok-str">"items"</span>),
    definition);

<span class="tok-com">// initial scan, then change stream with resume-token checkpoints</span>
<span class="tok-kw">await</span> sync.RunAsync(stoppingToken);`,
    },
    embedded: {
      plain: `using var engine = new MadeleneEngine(@"D:\\madelene");
var index = engine.CreateIndex(VectorIndexDefinition.FromJson("items", """
{
  "fields": [
    { "type": "vector", "path": "embedding", "numDimensions": 768, "similarity": "cosine" },
    { "type": "filter", "path": "sourceId" },
    { "type": "filter", "path": "tags" }
  ],
  "madelene": { "timeField": "timestamp", "bucket": "1.00:00:00" }
}
"""));

index.Upsert(new IndexDocument("item-1", vector, fields, timeUnixMs));
index.Flush(checkpoint: "my-feed-position");

var result = engine.Search("""
{ "$vectorSearch": { "index": "items", "path": "embedding",
    "queryVector": [ ... ], "numCandidates": 400, "limit": 20,
    "filter": { "sourceId": "src7", "tags": { "$in": ["alpha"] } } } }
""");`,
      html: `<span class="tok-kw">using var</span> engine = <span class="tok-kw">new</span> <span class="tok-typ">MadeleneEngine</span>(<span class="tok-str">@"D:\\madelene"</span>);
<span class="tok-kw">var</span> index = engine.CreateIndex(<span class="tok-typ">VectorIndexDefinition</span>.FromJson(<span class="tok-str">"items"</span>, <span class="tok-str">"""
{
  "fields": [
    { "type": "vector", "path": "embedding", "numDimensions": 768, "similarity": "cosine" },
    { "type": "filter", "path": "sourceId" },
    { "type": "filter", "path": "tags" }
  ],
  "madelene": { "timeField": "timestamp", "bucket": "1.00:00:00" }
}
"""</span>));

index.Upsert(<span class="tok-kw">new</span> <span class="tok-typ">IndexDocument</span>(<span class="tok-str">"item-1"</span>, vector, fields, timeUnixMs));
index.Flush(checkpoint: <span class="tok-str">"my-feed-position"</span>);

<span class="tok-kw">var</span> result = engine.Search(<span class="tok-str">"""
{ "$vectorSearch": { "index": "items", "path": "embedding",
    "queryVector": [ ... ], "numCandidates": 400, "limit": 20,
    "filter": { "sourceId": "src7", "tags": { "$in": ["alpha"] } } } }
"""</span>);`,
    },
  };

  let activeCode = 'rewrite';
  const codeBlock = document.getElementById('code-block');
  const codeCopyBtn = document.getElementById('code-copy-btn');
  document.querySelectorAll('[data-code]').forEach((tab) => {
    tab.addEventListener('click', () => {
      activeCode = tab.dataset.code;
      document.querySelectorAll('[data-code]').forEach((t) =>
        t.setAttribute('aria-selected', String(t === tab))
      );
      if (codeBlock) codeBlock.innerHTML = `<code>${codeSnippets[activeCode].html}</code>`;
    });
  });
  if (codeCopyBtn) {
    codeCopyBtn.addEventListener('click', () => {
      copyText(codeSnippets[activeCode].plain, codeCopyBtn);
    });
  }

  const benchCommands = {
    npy: `dotnet run -c Release --project tools/Madelene.Bench -- \\
  --vectors data.npy \\
  --query-vectors queries.npy \\
  --rows 5000000`,
    synth: `dotnet run -c Release --project tools/Madelene.Bench -- \\
  --rows 1000000 --days 1`,
    real: `# fetch shards with tools/datasets/fetch.py (python -I), then:
dotnet run -c Release --project tools/Madelene.Bench -- real \\
  --name dc100m --shards-dir D:/shards \\
  --query-dir D:/queries --dir D:/bench/dc100m \\
  --results bench-results --days 100`,
  };

  let activeBenchCmd = 'npy';
  const benchCmdBlock = document.getElementById('bench-cmd-block');
  const benchCopyBtn = document.getElementById('bench-copy-btn');
  document.querySelectorAll('[data-bench-cmd]').forEach((tab) => {
    tab.addEventListener('click', () => {
      activeBenchCmd = tab.dataset.benchCmd;
      document.querySelectorAll('[data-bench-cmd]').forEach((t) =>
        t.setAttribute('aria-selected', String(t === tab))
      );
      if (benchCmdBlock) {
        benchCmdBlock.innerHTML = `<code>${benchCommands[activeBenchCmd]
          .replace(/&/g, '&amp;')
          .replace(/</g, '&lt;')}</code>`;
      }
    });
  });
  if (benchCopyBtn) {
    benchCopyBtn.addEventListener('click', () => {
      copyText(benchCommands[activeBenchCmd], benchCopyBtn);
    });
  }

  document.querySelectorAll('[role="tablist"]').forEach((list) => {
    const tabs = Array.from(list.querySelectorAll('[role="tab"]'));
    list.addEventListener('keydown', (e) => {
      if (e.key !== 'ArrowRight' && e.key !== 'ArrowLeft') return;
      const idx = tabs.indexOf(document.activeElement);
      if (idx === -1) return;
      e.preventDefault();
      const next = tabs[(idx + (e.key === 'ArrowRight' ? 1 : tabs.length - 1)) % tabs.length];
      next.focus();
      next.click();
    });
  });
})();
