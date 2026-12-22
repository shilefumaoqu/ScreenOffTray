      const $ = id => document.getElementById(id);
      const desktop = $("desktop");
      const tray = document.documentElement.dataset.surface === "tray";
      const send = (kind, value) => chrome.webview.postMessage({ kind, value });
      const hostMessageLimit = 16384;
      let live, applied, draft, busy = false, connected = true, page = "general", errorTimer;
      let localizedLanguage, themeKey, painted = false, whitelistChanging = false;
      const regionKeys = new Map();
      let language = document.documentElement.dataset.language;
      let measuredTrayHeight = 0;
      const playbackIcons = new Map(), playbackAvatars = new Map();
      const changed = (region, ...values) => {
        const key = JSON.stringify(values);
        if (regionKeys.get(region) === key) return false;
        regionKeys.set(region, key);
        return true;
      };
      const listBusy = () => connected && (whitelistChanging || !!(live && live.SavingWhitelist));
      const normalizeForm = values => ({ ...values, HotkeyEdited: false, IdleUpdateDownloads: !!values.IdleUpdateDownloads, InterfaceTheme: theme(values.InterfaceTheme).join("-") });
      const label = (zh, en) => language === "en" ? en : zh;
      const t = key => i18n[language][key] || key;
      const theme = value => {
        const [color, material] = (value || "system").split("-");
        return [color, material || "glass"];
      };
      const darkSystem = () => document.documentElement.dataset.systemDark === "true";
      const dirty = () => !!draft && JSON.stringify(draft) !== JSON.stringify(applied);
      window.screenOffTrayPresentation = () => ({ Page: page, Draft: dirty() ? draft : null });
      const rememberPresentation = () => send("presentation", window.screenOffTrayPresentation());
      const display = (id, visible, mode = "") => { $(id).style.display = visible ? mode : "none"; };
      const displayHotkey = key => (key || "").split("+").join(" + ");
      const bounded = value => Math.max(1, Math.min(1440, Number(value) || 1));
      i18n["zh-CN"].sub_updates = "启动后及每 24 小时检查，有新版时提醒";
      i18n["zh-CN"].sub_idle_updates = "空闲时后台下载并校验，安装前仍需确认";
      i18n["zh-CN"].about_tagline = "屏幕熄屏与防烧屏，后台任务照常运行";
      i18n["en"].about_tagline = "Monitor off & OLED guard, background tasks keep running";
      i18n["zh-CN"].repo_t = "项目主页";
      i18n["zh-CN"].repo_s = "github.com/shilefumaoqu/ScreenOffTray";
      i18n["en"].repo_t = "Project homepage";
      i18n["en"].repo_s = "github.com/shilefumaoqu/ScreenOffTray";
      const idleUpdatesRow = !tray && $("swIdleUpdates") ? $("swIdleUpdates").closest(".row") : null;
      if (idleUpdatesRow) idleUpdatesRow.classList.add("sub-row");
      let aboutTagline = $("aboutTagline");
      if (!tray && !aboutTagline && $("updateStatusLine")) {
        aboutTagline = document.createElement("div");
        aboutTagline.id = "aboutTagline";
        aboutTagline.className = "about-tagline";
        aboutTagline.dataset.i18n = "about_tagline";
        $("updateStatusLine").parentNode.insertBefore(aboutTagline, $("updateStatusLine"));
      }
      if (!tray && !$("btnOpenRepo") && $("btnOpenHelp")) {
        const helpRow = $("btnOpenHelp").closest(".row");
        if (helpRow && helpRow.parentNode) {
          const repoRow = document.createElement("div");
          repoRow.className = "row";
          const repoInfo = document.createElement("div");
          repoInfo.className = "row-info";
          const repoTitle = document.createElement("div");
          repoTitle.className = "row-title";
          repoTitle.dataset.i18n = "repo_t";
          const repoSub = document.createElement("div");
          repoSub.className = "row-sub";
          repoSub.dataset.i18n = "repo_s";
          repoInfo.append(repoTitle, repoSub);
          const repoBtn = document.createElement("button");
          repoBtn.className = "link-btn";
          repoBtn.id = "btnOpenRepo";
          repoBtn.type = "button";
          repoBtn.dataset.i18n = "btn_open";
          repoRow.append(repoInfo, repoBtn);
          helpRow.parentNode.appendChild(repoRow);
        }
      }

      function renderTheme(value) {
        const [pref, material] = theme(value);
        const color = pref === "system" ? (darkSystem() ? "dark" : "light") : pref;
        const key = pref + "/" + color + "/" + material + "/" + language;
        if (key === themeKey) return;
        const first = themeKey === undefined;
        themeKey = key;
        if (desktop.dataset.color !== color || desktop.dataset.material !== material || first) {
          desktop.dataset.color = color;
          desktop.dataset.material = material;
          send("theme", color + "/" + material);
        }
        for (const [id, choice] of [["colorSeg", pref], ["materialSeg", material], ["langSeg", language]])
          $(id).querySelectorAll("button").forEach(b => b.classList.toggle("active", b.dataset.val === choice));
        document.querySelectorAll(".swatch-card").forEach(b => {
          const active = b.dataset.preset === color + "-" + material;
          b.classList.toggle("active", active);
          b.classList.toggle("is-system", active && pref === "system");
          if (active && pref === "system") b.dataset.autoLabel = label("自动", "Auto");
        });
      }

      function navigate(next) {
        page = next;
        const titles = { general: "nav_general", playback: "nav_playback", appearance: "nav_appearance", about: "nav_about" };
        document.querySelectorAll(".side-btn").forEach(b => b.classList.toggle("active", b.dataset.page === page));
        document.querySelectorAll(".page-pane").forEach(p => p.classList.toggle("active", p.id === "pane-" + page));
        $("pageTitle").textContent = t(titles[page]);
        document.querySelector(".page-scroll").scrollTop = 0;
        if (live) paintPlayback();
        if (page === "playback")
          for (const [key, avatars] of playbackAvatars)
            for (const avatar of avatars) applyAvatarIcon(avatar, playbackIcons.get(key));
        send("playbackVisible", page === "playback");
        rememberPresentation();
        acknowledge();
      }

      function localize() {
        if (localizedLanguage === language) return;
        localizedLanguage = language;
        document.querySelectorAll("[data-i18n]").forEach(el => { el.textContent = t(el.dataset.i18n); });
        document.documentElement.lang = language;
        $("whitelistSearch").placeholder = label("筛选应用或路径…", "Filter apps or paths…");
        $("aboutVersion").textContent = "v" + document.documentElement.dataset.version;
        $("pageTitle").textContent = t("nav_" + (page === "general" ? "general" : page));
        if (!tray) paintReleaseHistory();
      }


      function paintReleaseHistory() {
        const history = $("releaseHistory"), list = $("releaseVersions");
        if (history.hidden || list.dataset.language === language) return;
        const entries = JSON.parse($("releaseHistoryData").textContent);
        const expanded = new Set(Array.from(list.querySelectorAll("details[open]"), entry => entry.dataset.release));
        const groups = { added: label("新增", "Added"), improved: label("改进", "Improved"), fixed: label("修复", "Fixed") };
        const firstRender = !list.dataset.language;
        list.replaceChildren(...entries.map((release, index) => {
          const details = element("details", "release-version");
          details.dataset.release = release.Version + (release.Candidate ? "-candidate" : "");
          details.open = firstRender ? index === 0 : expanded.has(details.dataset.release);
          const summary = element("summary", ""), caption = element("div", "");
          const current = release.Candidate && release.Version === document.documentElement.dataset.version;
          const suffix = release.Candidate ? (current ? label(" · 当前候选", " · Current candidate") : label(" · 候选", " · Candidate")) : "";
          caption.append(element("div", "release-title", release.Version + suffix));
          const sections = release.Sections.map(section => ({
            label: groups[section.Kind], items: language === "en" ? section.En : section.Zh
          }));
          const summaryParts = [release.Date, ...sections.map(section => section.label + " " + section.items.length + label(" 项", ""))];
          caption.append(element("div", "row-sub", summaryParts.filter(Boolean).join(" · ")));
          summary.append(caption);
          const body = element("div", "release-details");
          for (const section of sections) {
            const items = element("ul", "");
            for (const item of section.items) items.append(element("li", "", item));
            body.append(element("h3", "", section.label), items);
          }
          details.append(summary, body);
          return details;
        }));
        list.dataset.language = language;
      }

      function paintTray() {
        const q = live.Tray;
        $("menuStatusMain").textContent = q.Title;
        $("menuStatusSub").textContent = q.Description;
        display("menuStatusSub", !!q.Description);
        $("menuStatusDot").className = "status-dot " + ({ Warning: "warning", Playing: "accent", Paused: "muted" }[q.Tone] || "");
        $("menuScreenCount").textContent = q.Screens > 0 ? q.Screens + label(" 屏", q.Screens === 1 ? " screen" : " screens") : "";
        display("menuScreenCount", q.Screens > 0);
        $("menuHotkeyLabel").textContent = q.Hotkey;
        $("menuPauseText").textContent = q.Paused ? label("恢复自动关屏", "Resume auto display off") : label("暂停自动关屏", "Pause auto display off");
        $("menuTogglePause").disabled = !q.CanPause;
        $("menuTurnOff").disabled = !q.CanTurnOff;
        $("menuExit").disabled = !q.CanExit;
        $("menuOpenSettings").disabled = !q.CanSettings;
        display("menuQuickWhitelist", !!q.Playing, "flex");
        $("menuQuickWhitelistText").textContent = label("将 " + q.Playing + " 加入白名单", 'Allowlist "' + q.Playing + '"');
        $("menuPresets").querySelectorAll("button").forEach(b => {
          b.disabled = !q.CanEdit;
          b.classList.toggle("active", Number(b.dataset.min) === q.Minutes);
        });
        renderTheme(q.Theme);
        $("trayMenu").classList.add("open");
      }

      function paintForm() {
        if (!live) return;
        renderTheme(draft ? draft.InterfaceTheme : null);
        const blocked = !draft || busy || !connected || live.Saving || (live.MigrationChoices || []).length > 0;
        if (!changed("form", draft, applied, blocked, busy, live.Saving)) return;
        $("saveBar").classList.toggle("visible", dirty() || busy);
        $("btnSave").disabled = blocked || !dirty();
        $("btnDiscard").disabled = busy || live.Saving;
        for (const id of ["minInput", "minUp", "minDown", "hotkeyInput", "btnResetHotkey", "swStartup", "swUpdates", "swIdleUpdates", "swLimit"])
          $(id).disabled = blocked;
        for (const id of ["limitInput", "limitDown", "limitUp"]) $(id).disabled = blocked || !draft.LimitEnabled;
        document.querySelectorAll("#pane-appearance button, #minutePresets button").forEach(b => { b.disabled = blocked; });
        if (draft) {
          if (document.activeElement !== $("minInput")) $("minInput").value = draft.Minutes;
          if (document.activeElement !== $("limitInput")) $("limitInput").value = draft.LimitMinutes;
          $("hotkeyInput").value = displayHotkey(draft.Hotkey);
          for (const [id, value] of [["swStartup", draft.Startup], ["swUpdates", draft.AutomaticUpdates], ["swIdleUpdates", draft.IdleUpdateDownloads], ["swLimit", draft.LimitEnabled]]) {
            $(id).classList.toggle("checked", value);
            $(id).setAttribute("aria-checked", value);
          }
          $("limitStepper").style.opacity = draft.LimitEnabled ? "1" : "0.45";
          if (idleUpdatesRow) {
            idleUpdatesRow.classList.toggle("collapsed", !draft.AutomaticUpdates);
            idleUpdatesRow.inert = !draft.AutomaticUpdates;
          }
          $("swIdleUpdates").disabled = blocked || !draft.AutomaticUpdates;
          $("minutePresets").querySelectorAll("button").forEach(b => b.classList.toggle("active", Number(b.dataset.min) === draft.Minutes));
        }
      }

      const noticeLanguage = suffix => live[suffix + (language === "en" ? "En" : "Zh")];
      let acknowledged = "";
      function acknowledge() {
        if (!live || !live.SceneWarningId || page !== "general" || !document.hasFocus() || document.hidden) return;
        const header = $("statusStrip").getBoundingClientRect();
        const viewport = document.querySelector(".page-scroll").getBoundingClientRect();
        if (header.top < viewport.top - 1 || header.bottom > viewport.bottom + 1 || acknowledged === live.SceneWarningId) return;
        acknowledged = live.SceneWarningId;
        send("acknowledge", String(live.SceneWarningId));
      }

      function paintStatus() {
        const working = live.Checking || live.Preparing || live.Settling;
        const ready = live.Ready && !working;
        const alert = !live.Ready && !working;
        const sidebarLabel = live.Preparing ? label("准备中", "Preparing") :
          working ? label("核验中", "Checking") :
          ready ? label("屏幕已就绪", "Ready") : label("未就绪", "Not ready");
        const paused = ready && live.UserPaused;
        const idle = ready && applied && !live.AutoOffBlocked && !paused;
        const protection = noticeLanguage("Protection");
        const statusText = noticeLanguage("Status");
        const detail = noticeLanguage("Detail");
        const choices = live.MigrationChoices || [];
        if (!changed("status", language, sidebarLabel, working, ready, paused, !!idle, applied && applied.Minutes,
            draft && draft.Minutes, statusText, protection, detail, live.CanPrepare, live.CanRecheck,
            live.Saving, live.Diagnostics, choices, connected, busy, live.SceneWarningId)) return;
        const edited = idle && draft && draft.Minutes !== applied.Minutes;
        const timeout = idle ? label(applied.Minutes + " 分钟自动关屏", "Auto off · " + applied.Minutes + " min") : "";
        const status = ready ? label("屏幕已就绪", "Screen ready") : (statusText || "").replace(/^✓\s*/, "");
        $("stripTitle").textContent = status;
        const sidebar = $("sidebarStatus");
        sidebar.textContent = sidebarLabel;
        sidebar.title = status || sidebarLabel;
        sidebar.setAttribute("aria-label", sidebar.title);
        $("stripSub").textContent = protection || (ready ? label("显示器已匹配 · 已启用窗口位置恢复", "Display matched · Window position restoration enabled") : detail);
        $("stripBadge").className = "badge " + (paused ? "neutral" : "success");
        $("stripBadge").textContent = paused ? label("自动关屏已暂停", "Auto off paused") :
          edited ? label("保存后 · " + draft.Minutes + " 分钟", "After saving · " + draft.Minutes + " min") : timeout;
        $("stripBadge").title = edited ? timeout : "";
        display("stripBadge", paused || idle);
        $("statusStrip").classList.toggle("alert", alert);
        for (const id of ["stripDot", "sidebarDot"]) $(id).className = "status-dot" + (alert ? " warning" : working || paused ? " muted" : " pulse");
        display("btnDisplaySettings", alert, "inline-flex");
        display("btnOneClickFix", live.CanPrepare, "inline-flex");
        $("btnOneClickFix").disabled = !connected || busy || live.Saving;
        $("sidebarCheckBtn").disabled = $("btnRecheck").disabled = !connected || busy || !live.CanRecheck;
        $("diagnosticsText").textContent = live.Diagnostics || "";
        display("diagnostics", alert && !!live.Diagnostics);
        $("diagnostics").querySelector("summary").textContent = label("诊断详情", "Diagnostics");
        display("migration", choices.length > 0, "flex");
        const key = JSON.stringify([language, choices]);
        if ($("migration").dataset.choices !== key) {
          $("migration").dataset.choices = key;
          $("migrationOptions").replaceChildren(...choices.map(n => new Option(n + label(" 分钟", " min"), n)));
        }
        $("migrationLabel").textContent = label("请选择要保留的旧设置", "Choose which previous timeout to keep");
        $("migrationApply").textContent = label("应用", "Apply");
        $("migrationApply").disabled = busy || live.Saving || !connected;
        requestAnimationFrame(acknowledge);
      }

      function paintUpdate() {
        if (changed("progress", live.UpdatePercent))
          $("updateProgressFill").style.width = Math.max(0, Math.min(100, live.UpdatePercent || 0)) + "%";
        const phase = live.UpdatePhase;
        const updateStatus = live.UpdateUpToDate ? label("已是最新", "Up to date") : noticeLanguage("Update");
        if (changed("updateText", updateStatus)) $("updateStatusLine").textContent = updateStatus || "";
        if (changed("updateStatusStyle", !!updateStatus, !!live.UpdateUpToDate)) {
          $("updateStatusLine").classList.toggle("is-current", !!live.UpdateUpToDate);
          display("updateStatusLine", !!updateStatus, live.UpdateUpToDate ? "flex" : "");
          if (aboutTagline) aboutTagline.style.visibility = updateStatus ? "hidden" : "";
        }
        if (!changed("updateControls", language, phase, live.UpdateAvailable, live.UpdateCanDownload, busy, connected)) return;
        $("updateProgressTrack").classList.toggle("visible", phase === "downloading" || phase === "verifying");
        const button = $("btnCheckUpdate");
        button.textContent = phase === "ready" ? label("保存并重启更新", "Save & restart") :
          live.UpdateAvailable && live.UpdateCanDownload && phase !== "downloading" ? label("下载更新", "Download update") : t("btn_check_update");
        button.title = phase === "ready" ? label("保存并重启更新", "Save and restart to update") : "";
        button.setAttribute("aria-label", button.title || button.textContent);
        button.disabled = busy || !connected || ["checking", "downloading", "verifying", "applying"].includes(phase);
        display("updateCancel", ["downloading", "verifying"].includes(phase), "inline-flex");
        display("updateManual", live.UpdateAvailable, "inline-flex");
        $("updateCancel").textContent = label("取消下载", "Cancel download");
        $("updateManual").textContent = label("手动下载", "Manual download");
      }

      function element(tag, css, value) {
        const node = document.createElement(tag);
        node.className = css;
        if (value != null) node.textContent = value;
        return node;
      }

      function applyAvatarIcon(avatar, icon) {
        if (!icon || avatar.lastIcon === icon) return;
        avatar.lastIcon = icon;
        const image = element("img", "app-icon");
        image.alt = "";
        image.src = icon;
        avatar.classList.add("has-icon");
        avatar.style.background = "";
        avatar.replaceChildren(image);
      }

      const playbackActions = [];
      function paintPlaybackActions(force) {
        const waiting = listBusy();
        if (changed("closeGuard", waiting)) $("btnWinClose").disabled = waiting;
        if (page !== "playback") return;
        const blocked = waiting || busy || live.Saving || !connected;
        if (changed("playbackActions", blocked) || force)
          for (const [button, listed] of playbackActions) button.disabled = blocked || listed;
      }

      function changeWhitelist(kind, path) {
        if (listBusy() || busy || live.Saving || !connected) return;
        const message = { kind, value: path };
        // TemplateWindow checks the escaped JSON length in UTF-16 code units.
        if (JSON.stringify(message).length > hostMessageLimit) {
          notice(label("路径过长，无法提交白名单更改。", "The path is too long to submit this allowlist change."), 6500);
          return;
        }
        try {
          chrome.webview.postMessage(message);
        } catch {
          notice(label("未能提交白名单更改，请重试。", "Could not send the allowlist change. Try again."), 6500);
          return;
        }
        whitelistChanging = true;
        paintPlayback();
      }

      function paintPlayback() {
        paintPlaybackActions(false);
        if (page !== "playback") return;
        const sources = live.Sources || [], paths = live.Whitelist || [];
        const query = $("whitelistSearch").value.trim().toLowerCase();
        const unconfirmed = label("发声状态待确认", "Audio playback status unconfirmed");
        const summary = listBusy() ? label("正在保存白名单…", "Saving allowlist…") :
          noticeLanguage("Protection") || (!live.AudioKnown ? unconfirmed :
            sources.some(s => !s.PlaybackUnconfirmed) ? label("检测到软件正在播放", "Playback detected") :
            sources.length ? unconfirmed : label("当前没有检测到播放", "No active playback detected"));
        if (changed("playbackSummary", summary)) $("playbackSummary").textContent = summary;
        if (!changed("playbackRows", sources, paths, live.PlaybackLimitReached, live.UserPaused, language, query)) return;
        playbackAvatars.clear();
        playbackActions.length = 0;
        $("whitelistHeading").textContent = label("白名单（" + paths.length + "）", "Allowlist (" + paths.length + ")");
        const name = path => path.split(/[\\/]/).pop().replace(/\.exe$/i, "");
        const row = (path, title, subtitle, playing, alreadyListed, protectedNow) => {
          const result = element("div", "row");
          const left = element("div", "app-row-left");
          const avatar = element("span", "app-avatar", Array.from(title).slice(0, 2).join("").toUpperCase());
          const key = path.toLowerCase();
          if (!playbackAvatars.has(key)) playbackAvatars.set(key, []);
          playbackAvatars.get(key).push(avatar);
          avatar.style.background = "var(--accent)";
          applyAvatarIcon(avatar, playbackIcons.get(key));
          const info = element("div", "row-info");
          const text = element("div", playing ? "row-sub" : "whitelist-path", subtitle);
          text.title = subtitle;
          info.append(element("div", "row-title", title), text);
          left.append(avatar, info);
          const action = element("button", "btn", playing ? (alreadyListed ? label("已加入", "Added") : label("加入", "Add")) : label("移除", "Remove"));
          playbackActions.push([action, alreadyListed]);
          action.addEventListener("click", () => changeWhitelist(playing ? "whitelistAdd" : "whitelistRemove", path));
          const controls = element("div", "row-ctrl");
          if (playing) controls.append(element("span", protectedNow ? "badge success" : "badge neutral",
            protectedNow ? label("保护中", "Protected") : alreadyListed ? label("已加入", "Listed") : label("未保护", "Unlisted")));
          controls.append(action);
          result.append(left, controls);
          return result;
        };
        $("playingList").replaceChildren(...sources.map(s => row(s.Path, s.Name || name(s.Path),
          (s.PlaybackUnconfirmed ? unconfirmed : label("正在播放", "Playing")) +
          (live.PlaybackLimitReached && s.Whitelisted ? label(" · 已到兜底上限，播放保护已结束", " · Playback protection limit reached") :
           s.Protected ? label(" · 暂不自动关屏", " · Keeping screen awake") :
           live.UserPaused && s.Whitelisted ? label(" · 自动关屏已手动暂停", " · Auto off manually paused") :
           s.Whitelisted ? label(" · 白名单保护当前未生效", " · Protection currently inactive") : label(" · 尚未加入白名单", " · Not allowlisted")), true, s.Whitelisted, s.Protected)));
        const names = new Map(sources.map(s => [s.Path.toLowerCase(), s.Name]));
        const matches = paths.filter(p => p.toLowerCase().includes(query) ||
          (names.get(p.toLowerCase()) || "").toLowerCase().includes(query));
        $("whitelistContainer").replaceChildren(...matches.map(p => row(p,
          names.get(p.toLowerCase()) || name(p), p, false, false, false)));
        if (!matches.length) {
          const empty = element("div", "row empty-list", query ? label("没有匹配的白名单软件", "No matching apps") : label("白名单为空", "Allowlist is empty"));
          $("whitelistContainer").append(empty);
        }
        paintPlaybackActions(true);
      }

      function paintSettings() {
        localize(); paintForm(); paintStatus(); paintUpdate(); paintPlayback();
      }

      function setDraft(field, value) {
        if (!draft || busy || !connected) return;
        draft[field] = value;
        if (field === "Language") { language = value; paintSettings(); }
        else {
          paintForm();
          if (field === "Minutes") paintStatus();
        }
        rememberPresentation();
      }

      function modifyNumber(id, field, step) {
        const input = $(id);
        input.addEventListener("input", () => {
          input.value = input.value.replace(/\D/g, "").slice(0, 4);
          if (input.value) setDraft(field, bounded(input.value));
        });
        input.addEventListener("blur", () => { if (draft) input.value = draft[field]; });
        $(id === "minInput" ? "minDown" : "limitDown").onclick = () => setDraft(field, bounded(draft[field] - step));
        $(id === "minInput" ? "minUp" : "limitUp").onclick = () => setDraft(field, bounded(draft[field] + step));
      }

      function notice(message, duration) {
        clearTimeout(errorTimer);
        $("toast").textContent = message;
        $("toast").classList.toggle("show", !!message);
        if (message) errorTimer = setTimeout(() => $("toast").classList.remove("show"), duration);
      }

      function close() {
        if (tray) { send("dismiss"); return; }
        if (listBusy()) return;
        if (!dirty() || confirm(label("关闭会放弃未保存的更改。继续关闭？", "Close and discard unsaved changes?"))) send("close");
      }

      if (tray) {
        for (const [id, action] of [["menuTogglePause", "togglePause"], ["menuTurnOff", "turnOff"], ["menuOpenSettings", "settings"], ["menuExit", "exit"]])
          $(id).onclick = () => send(action);
        $("menuQuickWhitelist").onclick = () => send("quickAllow", live.Tray.PlayingPath);
        $("menuPresets").querySelectorAll("button").forEach(b => { b.onclick = () => send("preset", Number(b.dataset.min)); });
        const menu = $("trayMenu");
        new ResizeObserver(() => {
          const height = Math.ceil(menu.getBoundingClientRect().height);
          if (live && height > 0 && height !== measuredTrayHeight) {
            measuredTrayHeight = height;
            send("trayHeight", height);
          }
        }).observe(menu, { box: "border-box" });
      } else {
        $("releaseHistoryToggle").addEventListener("click", () => {
          const history = $("releaseHistory");
          history.hidden = !history.hidden;
          $("releaseHistoryToggle").setAttribute("aria-expanded", String(!history.hidden));
          paintReleaseHistory();
        });
        document.querySelectorAll(".side-btn").forEach(b => { b.onclick = () => navigate(b.dataset.page); });
        document.querySelectorAll(".swatch-card").forEach(b => { b.onclick = () => setDraft("InterfaceTheme", b.dataset.preset); });
        for (const [id, field] of [["colorSeg", "color"], ["materialSeg", "material"], ["langSeg", "language"]])
          $(id).querySelectorAll("button").forEach(b => {
            b.onclick = () => {
              if (!draft) return;
              const [color, material] = theme(draft.InterfaceTheme);
              if (field === "language") setDraft("Language", b.dataset.val);
              else setDraft("InterfaceTheme", field === "color" ? b.dataset.val + "-" + material : color + "-" + b.dataset.val);
            };
          });
        modifyNumber("minInput", "Minutes", 1);
        modifyNumber("limitInput", "LimitMinutes", 5);
        $("minutePresets").querySelectorAll("button").forEach(b => { b.onclick = () => setDraft("Minutes", Number(b.dataset.min)); });
        for (const [id, field] of [["swStartup", "Startup"], ["swUpdates", "AutomaticUpdates"], ["swIdleUpdates", "IdleUpdateDownloads"], ["swLimit", "LimitEnabled"]])
          $(id).onclick = () => setDraft(field, !draft[field]);
        $("hotkeyInput").onfocus = () => send("capture", true);
        $("hotkeyInput").onblur = () => send("capture", false);
        $("hotkeyInput").onkeydown = e => { if (e.key !== "Tab" && e.key !== "Escape") e.preventDefault(); };
        $("btnResetHotkey").onclick = () => { draft.HotkeyEdited = true; setDraft("Hotkey", "Ctrl+Alt+F10"); };
        $("btnSave").onclick = () => send("save", draft);
        $("btnDiscard").onclick = () => {
          draft = { ...applied }; language = draft.Language; paintSettings();
          rememberPresentation();
        };
        $("btnCheckUpdate").onclick = () => {
          if (live.UpdatePhase === "ready") send("applyUpdate", draft);
          else send("update");
        };
        for (const [id, action] of [["btnRecheck", "recheck"], ["sidebarCheckBtn", "recheck"],
            ["btnDisplaySettings", "displaySettings"], ["btnRefreshPlaying", "refresh"], ["btnOpenHelp", "help"], ["btnOpenRepo", "repo"],
            ["updateCancel", "cancelUpdate"], ["updateManual", "manualUpdate"], ["btnWinMin", "minimize"]])
          $(id).onclick = () => send(action);
        $("btnOneClickFix").onclick = () => send("prepare", String(live.ModePreparationId));
        $("btnWinClose").onclick = close;
        $("migrationApply").onclick = () => send("migration", Number($("migrationOptions").value));
        $("whitelistSearch").oninput = () => { if (live) paintPlayback(); };
        $("playbackSummary").setAttribute("role", "status");
        document.querySelector(".page-scroll").addEventListener("scroll", acknowledge);
        window.addEventListener("focus", acknowledge);
      }

      document.addEventListener("keydown", e => { if (e.key === "Escape") close(); });
      localize();
      chrome.webview.addEventListener("message", ({ data }) => {
        switch (data.Kind) {
          case "state":
            live = data.State;
            if (tray) { paintTray(); break; }
            const values = live.Applied && normalizeForm(live.Applied);
            // The settings writer can expose the new theme before the save commits.
            if (values && applied && live.Saving && !data.Flag) values.InterfaceTheme = applied.InterfaceTheme;
            if (values && (changed("applied", values) || data.Flag)) {
              const edited = applied && !data.Flag ? Object.keys(draft).filter(field => draft[field] !== applied[field]) : [];
              const next = { ...values };
              for (const field of edited) next[field] = draft[field];
              applied = values;
              draft = next;
              language = draft.Language;
            }
            paintSettings();
            if (!painted) { painted = true; send("painted"); }
            break;
          case "saved":
            applied = normalizeForm(data.Values);
            changed("applied", applied);
            draft = { ...applied };
            language = draft.Language;
            paintSettings();
            notice(label("设置已保存", "Settings saved"), 2200);
            rememberPresentation();
            break;
          case "restorePresentation":
            if (tray || !live) break;
            if (data.Snapshot.Draft && applied) {
              draft = { ...applied, ...data.Snapshot.Draft };
              language = draft.Language;
              paintSettings();
            }
            if (["general", "playback", "appearance", "about"].includes(data.Snapshot.Page)) navigate(data.Snapshot.Page);
            break;
          case "playbackIcons":
            for (const [path, icon] of Object.entries(data.Icons)) {
              const key = path.toLowerCase();
              if (playbackIcons.get(key) === icon) continue;
              playbackIcons.set(key, icon);
              if (page === "playback")
                for (const avatar of playbackAvatars.get(key) || []) applyAvatarIcon(avatar, icon);
            }
            break;
          case "hotkey":
            if (draft && document.activeElement === $("hotkeyInput")) { draft.HotkeyEdited = true; setDraft("Hotkey", data.Error); }
            break;
          case "busy":
          case "disconnect":
            busy = !!data.Flag;
            if (data.Kind === "disconnect") { connected = false; whitelistChanging = false; }
            if (live) paintSettings();
            break;
          case "whitelistBusy":
            whitelistChanging = !!data.Flag;
            if (live) paintPlayback();
            break;
          case "error": notice(data.Error, 6500); break;
          case "reconnected": connected = true; acknowledged = ""; if (live) paintSettings(); send("capture", document.activeElement === $("hotkeyInput")); acknowledge(); break;
          case "theme": document.documentElement.dataset.systemDark = String(data.Flag); if (live) tray ? paintTray() : paintForm(); break;
          case "requestClose": close(); break;
        }
      });
      send("loaded");
