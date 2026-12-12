(() => {
  const PRESETS = {
    aggressive: {
      fingerLiftDelayMs: 130,
      settleDelayMs: 35,
      cooldownMs: 700,
      minTouchDurationMs: 30,
      freezeWatchdogMs: 1500
    },
    balanced: {
      fingerLiftDelayMs: 180,
      settleDelayMs: 45,
      cooldownMs: 950,
      minTouchDurationMs: 40,
      freezeWatchdogMs: 1800
    },
    gentle: {
      fingerLiftDelayMs: 240,
      settleDelayMs: 60,
      cooldownMs: 1400,
      minTouchDurationMs: 60,
      freezeWatchdogMs: 2200
    }
  };

  const els = {
    hwBadge: document.getElementById('hw-badge'),
    stateBadge: document.getElementById('state-badge'),
    btnResetNow: document.getElementById('btn-reset-now'),
    btnSimulate: document.getElementById('btn-simulate'),
    tpPackets: document.getElementById('metric-tp-packets'),
    colStatus: document.getElementById('metric-col-status'),
    extPackets: document.getElementById('metric-ext-packets'),
    totalResets: document.getElementById('metric-total-resets'),
    lastTime: document.getElementById('metric-last-time'),
    lastDuration: document.getElementById('metric-last-duration'),
    lastReason: document.getElementById('metric-last-reason'),
    fingerReadout: document.getElementById('finger-readout'),
    surface: document.getElementById('trackpad-surface'),
    touchDot: document.getElementById('touch-dot'),
    surfaceStatus: document.getElementById('surface-status-text'),
    coordsText: document.getElementById('coords-text'),
    liftTimerText: document.getElementById('lift-timer-text'),
    liftProgress: document.getElementById('lift-progress'),
    cooldownTimerText: document.getElementById('cooldown-timer-text'),
    cooldownProgress: document.getElementById('cooldown-progress'),
    inlineLiftMs: document.getElementById('inline-lift-ms'),
    inlineHotkey: document.getElementById('inline-hotkey'),
    saveIndicator: document.getElementById('save-indicator'),
    chkAuto: document.getElementById('chk-auto-enabled'),
    chkWatchdog: document.getElementById('chk-watchdog-enabled'),
    chkStartup: document.getElementById('chk-startup'),
    selMode: document.getElementById('sel-mode'),
    selHotkey: document.getElementById('sel-hotkey'),
    rngLift: document.getElementById('rng-lift-delay'),
    outLift: document.getElementById('out-lift-delay'),
    rngSettle: document.getElementById('rng-settle-delay'),
    outSettle: document.getElementById('out-settle-delay'),
    rngCooldown: document.getElementById('rng-cooldown'),
    outCooldown: document.getElementById('out-cooldown'),
    rngMinTouch: document.getElementById('rng-min-touch'),
    outMinTouch: document.getElementById('out-min-touch'),
    rngWatchdog: document.getElementById('rng-watchdog'),
    outWatchdog: document.getElementById('out-watchdog'),
    logBody: document.getElementById('event-log-body'),
    presetBtns: Array.from(document.querySelectorAll('[data-preset]'))
  };

  const sliderPairs = [
    [els.rngLift, els.outLift],
    [els.rngSettle, els.outSettle],
    [els.rngCooldown, els.outCooldown],
    [els.rngMinTouch, els.outMinTouch],
    [els.rngWatchdog, els.outWatchdog]
  ];

  let isEditingForm = false;
  let saveDebounceTimer = null;
  let initialConfigLoaded = false;

  function syncSliderCssVars(slider, outputEl) {
    slider.style.setProperty('--attr-min', slider.min || '0');
    slider.style.setProperty('--attr-max', slider.max || '100');
    slider.style.setProperty('--control-value', slider.value);
    const txt = `${slider.value} ms`;
    outputEl.textContent = txt;
    slider.setAttribute('aria-valuetext', txt);
  }

  for (const [slider, out] of sliderPairs) {
    syncSliderCssVars(slider, out);
    slider.addEventListener('input', () => {
      isEditingForm = true;
      syncSliderCssVars(slider, out);
      if (slider === els.rngLift) {
        els.inlineLiftMs.textContent = slider.value;
      }
      highlightMatchingPreset();
      scheduleSaveConfig();
    });
  }

  [els.chkAuto, els.chkWatchdog, els.chkStartup, els.selMode, els.selHotkey].forEach((control) => {
    control.addEventListener('change', () => {
      isEditingForm = true;
      if (control === els.selHotkey) {
        els.inlineHotkey.textContent = control.value;
      }
      scheduleSaveConfig(60);
    });
  });

  els.presetBtns.forEach((btn) => {
    btn.addEventListener('click', () => {
      const p = PRESETS[btn.dataset.preset];
      if (!p) return;
      isEditingForm = true;
      els.rngLift.value = String(p.fingerLiftDelayMs);
      els.rngSettle.value = String(p.settleDelayMs);
      els.rngCooldown.value = String(p.cooldownMs);
      els.rngMinTouch.value = String(p.minTouchDurationMs);
      els.rngWatchdog.value = String(p.freezeWatchdogMs);
      for (const [slider, out] of sliderPairs) {
        syncSliderCssVars(slider, out);
      }
      els.inlineLiftMs.textContent = String(p.fingerLiftDelayMs);
      highlightMatchingPreset();
      scheduleSaveConfig(40);
    });
  });

  function highlightMatchingPreset() {
    const cur = collectFormConfig();
    els.presetBtns.forEach((btn) => {
      const p = PRESETS[btn.dataset.preset];
      const match = p &&
        cur.fingerLiftDelayMs === p.fingerLiftDelayMs &&
        cur.settleDelayMs === p.settleDelayMs &&
        cur.cooldownMs === p.cooldownMs &&
        cur.minTouchDurationMs === p.minTouchDurationMs;
      btn.classList.toggle('active-preset', Boolean(match));
    });
  }

  function collectFormConfig() {
    return {
      autoResetEnabled: els.chkAuto.checked,
      mode: els.selMode.value,
      fingerLiftDelayMs: Number(els.rngLift.value),
      settleDelayMs: Number(els.rngSettle.value),
      cooldownMs: Number(els.rngCooldown.value),
      minTouchDurationMs: Number(els.rngMinTouch.value),
      freezeWatchdogEnabled: els.chkWatchdog.checked,
      freezeWatchdogMs: Number(els.rngWatchdog.value),
      panicHotkey: els.selHotkey.value,
      startWithWindows: els.chkStartup.checked,
      webPort: 17510
    };
  }

  function applyConfigToForm(cfg) {
    els.chkAuto.checked = Boolean(cfg.autoResetEnabled);
    els.chkWatchdog.checked = Boolean(cfg.freezeWatchdogEnabled);
    els.chkStartup.checked = Boolean(cfg.startWithWindows);
    els.selMode.value = cfg.mode || 'CombinedOsAndI2c';
    els.selHotkey.value = cfg.panicHotkey || 'F9';

    els.rngLift.value = String(cfg.fingerLiftDelayMs);
    els.rngSettle.value = String(cfg.settleDelayMs);
    els.rngCooldown.value = String(cfg.cooldownMs);
    els.rngMinTouch.value = String(cfg.minTouchDurationMs);
    els.rngWatchdog.value = String(cfg.freezeWatchdogMs);

    for (const [slider, out] of sliderPairs) {
      syncSliderCssVars(slider, out);
    }
    els.inlineLiftMs.textContent = String(cfg.fingerLiftDelayMs);
    els.inlineHotkey.textContent = cfg.panicHotkey || 'F9';
    highlightMatchingPreset();
  }

  function scheduleSaveConfig(delayMs = 220) {
    els.saveIndicator.textContent = 'Saving...';
    if (saveDebounceTimer) clearTimeout(saveDebounceTimer);
    saveDebounceTimer = setTimeout(async () => {
      try {
        const payload = collectFormConfig();
        const res = await fetch('/api/config', {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify(payload)
        });
        if (res.ok) {
          const snap = await res.json();
          els.saveIndicator.textContent = 'Saved ✓';
          isEditingForm = false;
          renderSnapshot(snap);
        } else {
          els.saveIndicator.textContent = 'Save error';
          isEditingForm = false;
        }
      } catch {
        els.saveIndicator.textContent = 'Offline';
        isEditingForm = false;
      }
    }, delayMs);
  }

  els.btnResetNow.addEventListener('click', async () => {
    els.btnResetNow.disabled = true;
    try {
      await fetch('/api/reset', { method: 'POST' });
      await pollState();
    } finally {
      els.btnResetNow.disabled = false;
    }
  });

  els.btnSimulate.addEventListener('click', async () => {
    els.btnSimulate.disabled = true;
    try {
      await fetch('/api/simulate-touch', { method: 'POST' });
    } finally {
      setTimeout(() => {
        els.btnSimulate.disabled = false;
      }, 900);
    }
  });

  function formatStateBadge(state) {
    switch (state) {
      case 'Touching':
        return ['Touching Surface', 'badge badge-ok'];
      case 'TypingGuard':
        return ['Typing Guard Active (Resets Locked)', 'badge badge-neutral'];
      case 'PendingLiftReset':
        return ['Finger Lifted — Arming Reset', 'badge badge-warn'];
      case 'WaitingCooldown':
        return ['Armed — Cooldown Active', 'badge badge-warn'];
      case 'Recalibrating':
        return ['Recalibrating ELAN0751 I2C...', 'badge badge-warn'];
      case 'Paused':
        return ['Auto-Reset Paused', 'badge badge-neutral'];
      default:
        return ['Armed — Zero Idle Overhead', 'badge badge-ok'];
    }
  }

  function renderSnapshot(s) {
    if (!initialConfigLoaded || !isEditingForm) {
      applyConfigToForm(s.config);
      initialConfigLoaded = true;
    }

    els.hwBadge.textContent = s.hardwareConnected ? 'ELAN0751 I2C Connected' : 'ELAN0751 Disconnected';
    els.hwBadge.className = s.hardwareConnected ? 'badge badge-ok' : 'badge badge-warn';

    const [stateLabel, stateClass] = formatStateBadge(s.statusState);
    els.stateBadge.textContent = stateLabel;
    els.stateBadge.className = stateClass;

    els.tpPackets.textContent = Number(s.touchpadPackets).toLocaleString();
    els.extPackets.textContent = Number(s.externalMousePackets).toLocaleString();
    els.totalResets.textContent = Number(s.totalResets).toLocaleString();
    els.colStatus.textContent = `Col03: ${s.col03Connected ? 'OK' : '—'} · Col04: ${s.col04Connected ? 'OK' : '—'} · OS PTP: ${s.osTouchpadEnabled ? 'ON' : 'OFF'}`;

    els.lastTime.textContent = `Last: ${s.lastResetTime}`;
    els.lastDuration.textContent = s.totalResets > 0 ? `${s.lastResetDurationMs} ms` : '— ms';
    els.lastReason.textContent = s.lastResetReason;

    const fCount = s.activeFingers || 0;
    els.fingerReadout.textContent = `${fCount} ${fCount === 1 ? 'Finger' : 'Fingers'}`;
    els.fingerReadout.className = fCount > 0 ? 'badge badge-ok' : 'badge badge-neutral';

    els.surface.classList.toggle('is-touching', fCount > 0);
    els.surface.classList.toggle('is-resetting', s.statusState === 'Recalibrating');

    els.coordsText.textContent = `X: ${s.lastX} / ${s.maxX} · Y: ${s.lastY} / ${s.maxY}`;

    if (fCount > 0) {
      const pctX = Math.min(96, Math.max(4, (s.lastX / Math.max(1, s.maxX)) * 100));
      const pctY = Math.min(94, Math.max(6, (s.lastY / Math.max(1, s.maxY)) * 100));
      els.touchDot.style.left = `${pctX}%`;
      els.touchDot.style.top = `${pctY}%`;
      els.touchDot.hidden = false;
      els.surfaceStatus.textContent = 'Tracking live ELAN0751 contact (reset deferred until finger lifts)';
    } else {
      els.touchDot.hidden = true;
      els.surfaceStatus.textContent = s.armedForLiftReset
        ? 'Finger lifted — waiting for idle threshold to recalibrate baseline...'
        : 'Surface idle — zero resets executed until touchpad is used';
    }

    const liftTarget = Math.max(1, s.config.fingerLiftDelayMs);
    els.liftProgress.max = liftTarget;
    els.liftProgress.value = s.armedForLiftReset ? Math.min(liftTarget, s.sinceLiftMs) : 0;
    els.liftTimerText.textContent = fCount > 0
      ? 'Finger Down (0 ms)'
      : `${Math.min(99999, s.sinceLiftMs)} ms`;

    const cdMax = Math.max(1, s.config.cooldownMs);
    els.cooldownProgress.max = cdMax;
    els.cooldownProgress.value = Math.min(cdMax, s.cooldownRemainingMs);
    els.cooldownTimerText.textContent = s.cooldownRemainingMs > 0
      ? `${s.cooldownRemainingMs} ms`
      : 'Ready (0 ms)';

    renderLog(s.recentEvents || []);
  }

  function renderLog(events) {
    if (!events.length) {
      els.logBody.innerHTML = '<tr><td colspan="6" class="empty-row">No events recorded yet.</td></tr>';
      return;
    }

    const rowsHtml = events.map((ev) => {
      const statusPill = ev.readbackVerified
        ? '<span class="badge badge-ok">PTP Verified</span>'
        : '<span class="badge badge-warn">Unverified</span>';
      return `<tr>
        <td>${escapeHtml(ev.timestamp)}</td>
        <td>${escapeHtml(ev.reason)}</td>
        <td>${escapeHtml(ev.mode)}</td>
        <td>${ev.durationMs} ms</td>
        <td>${statusPill}</td>
        <td>${escapeHtml(ev.detail)}</td>
      </tr>`;
    }).join('');

    els.logBody.innerHTML = rowsHtml;
  }

  function escapeHtml(str) {
    return String(str ?? '')
      .replaceAll('&', '&amp;')
      .replaceAll('<', '&lt;')
      .replaceAll('>', '&gt;')
      .replaceAll('"', '&quot;');
  }

  async function pollState() {
    try {
      const res = await fetch('/api/state', { cache: 'no-store' });
      if (!res.ok) return;
      const data = await res.json();
      renderSnapshot(data);
    } catch {
      els.hwBadge.textContent = 'Daemon Offline';
      els.hwBadge.className = 'badge badge-warn';
    }
  }

  pollState();
  setInterval(() => {
    if (!document.hidden) {
      pollState();
    }
  }, 250);
})();
