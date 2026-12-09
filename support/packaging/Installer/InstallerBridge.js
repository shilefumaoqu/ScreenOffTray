(function () {
  "use strict";

  var bridge = window.chrome && window.chrome.webview;
  if (!bridge) return;

  document.documentElement.dataset.surface = "installer";

  var card = document.getElementById("cardWin");
  var dirInput = document.getElementById("dirInput");
  var btnBrowse = document.getElementById("btnBrowse");
  var btnInstall = document.getElementById("btnInstall");
  var btnInstallText = document.getElementById("btnInstallText");
  var btnFinish = document.getElementById("btnFinish");
  var btnLog = document.getElementById("btnLog");
  var btnClose = document.getElementById("btnClose");
  var doneSeal = document.getElementById("doneSeal");
  var sealSvg = document.getElementById("sealSvg");
  var resultSubtitle = document.getElementById("s2");
  var noticeBox = document.getElementById("noticeBox");
  var noticeText = document.getElementById("noticeText");
  var progNote = document.getElementById("progNote");
  resultSubtitle.style.overflowWrap = "break-word";
  if (noticeText) noticeText.style.overflowWrap = "break-word";
  var state = {
    upgrade: false,
    directory: dirInput.value,
    step: 0,
    result: "",
    busy: false,
    hasLog: false
  };

  function post(kind, value) {
    bridge.postMessage({ kind: kind, value: value });
  }

  function showStep(step) {
    state.step = step;
    for (var i = 0; i < 3; i++) {
      document.getElementById("pane-" + i).classList.toggle("active", i === step);
    }
  }

  function setProgress(percent, phase) {
    var value = Math.max(0, Math.min(100, Number(percent) || 0));
    document.getElementById("progBar").style.width = value + "%";
    document.getElementById("progPct").textContent = value + "%";
    document.getElementById("progPhase").textContent = phase || "正在安装…";
  }

  function setSeal(tone) {
    if (tone === "error") {
      doneSeal.className = "status-seal error";
      sealSvg.innerHTML = '<line x1="12" y1="8" x2="12" y2="13"/><circle cx="12" cy="17" r="1" fill="#FFFFFF" stroke="none"/>';
    } else if (tone === "warn") {
      doneSeal.className = "status-seal warn";
      sealSvg.innerHTML = '<line x1="12" y1="8" x2="12" y2="13"/><circle cx="12" cy="17" r="1" fill="#FFFFFF" stroke="none"/>';
    } else {
      doneSeal.className = "status-seal";
      sealSvg.innerHTML = '<polyline points="20 6 9 17 4 12"/>';
    }
  }

  function setNotice(tone, text) {
    if (!noticeBox || !noticeText) {
      resultSubtitle.textContent = text;
      return;
    }
    noticeBox.className = "notice-box " + (tone || "tone-success");
    noticeText.textContent = text;
  }

  function defaultProgNote() {
    return state.upgrade
      ? "现有驱动与个人设置不会丢失，请勿强行关闭窗口"
      : "安装进行中请勿强行关闭，完成后会自动核验文件";
  }

  function renderInstall() {
    state.busy = false;
    state.result = "";
    state.hasLog = false;
    card.className = "card-win";
    dirInput.value = state.directory;
    dirInput.readOnly = false;
    btnBrowse.disabled = false;
    btnBrowse.textContent = "更改";
    btnBrowse.title = "选择安装目录";
    document.getElementById("t0").textContent = state.upgrade ? "升级 ScreenOffTray" : "ScreenOffTray";
    document.getElementById("s0").textContent = state.upgrade
      ? "保留虚拟显示驱动与个人设置，也可更改安装目录"
      : "只熄屏省电与防烧屏，下载和后台任务照常运行";
    btnInstall.disabled = false;
    if (btnInstallText) {
      btnInstallText.textContent = state.upgrade ? "立即升级" : "立即安装";
    } else {
      btnInstall.textContent = state.upgrade ? "立即升级" : "立即安装";
    }
    if (btnLog) btnLog.hidden = true;
    showStep(0);
  }

  function renderResult(kind, message, options) {
    var opts = options || {};
    state.busy = false;
    state.result = kind;
    state.step = 2;
    state.hasLog = Boolean(opts.hasLog);

    if (kind === "success") {
      card.className = "card-win state-done";
      setSeal("success");
      document.getElementById("t2").textContent = opts.title || (state.upgrade ? "升级完成" : "已准备就绪");
      resultSubtitle.textContent = state.upgrade
        ? "原有显示驱动、白名单与外观设置均已保留"
        : "程序文件与虚拟显示驱动已安装完成";
      setNotice("tone-success", state.upgrade
        ? "新版程序已核验通过，点击下方按钮即可以普通权限启动。"
        : "首次启动将自动检查显示条件；符合条件的单屏会自动匹配，期间可能短暂闪屏。");
      btnFinish.textContent = state.upgrade ? "完成并启动" : "完成并配置";
    } else if (kind === "finishError") {
      card.className = "card-win state-warn";
      setSeal("warn");
      document.getElementById("t2").textContent = opts.title || "文件已装好，暂未自动启动";
      resultSubtitle.textContent = state.upgrade
        ? "程序已完成更新，无需重复安装驱动"
        : "程序已完成安装，无需重复安装驱动";
      setNotice("tone-warn", message || "暂时无法自动拉起程序，请点击重试或直接从开始菜单打开 ScreenOffTray。");
      btnFinish.textContent = "重试启动";
    } else if (kind === "reboot") {
      card.className = "card-win state-warn";
      setSeal("warn");
      document.getElementById("t2").textContent = opts.title || "请重启电脑";
      resultSubtitle.textContent = "程序文件已就绪，虚拟显示驱动需重启后生效";
      setNotice("tone-warn", message || "不会自动重启电脑。请手动重启后再次运行安装包完成检查。");
      btnFinish.textContent = "知道了";
    } else {
      var isRunningHint = opts.title && opts.title.indexOf("退出") >= 0;
      card.className = "card-win state-error";
      setSeal("error");
      document.getElementById("t2").textContent = opts.title || (state.upgrade ? "升级未完成" : "安装未完成");
      resultSubtitle.textContent = isRunningHint
        ? "旧程序当前仍在运行，尚未修改任何文件"
        : (state.upgrade ? "升级过程遇到问题，请查看下方说明" : "安装过程遇到问题，请查看下方说明");
      setNotice("tone-error", message || "安装程序未能完成，请返回后重试。");
      btnFinish.textContent = "返回重试";
    }

    if (btnLog) {
      btnLog.hidden = !state.hasLog;
    }
    btnFinish.disabled = false;
    showStep(2);
  }

  btnBrowse.onclick = function () {
    if (state.step !== 0 || state.busy) return;
    post("browse");
  };

  btnInstall.onclick = function () {
    if (state.step !== 0 || state.busy) return;
    var directory = dirInput.value.replace(/^\s+|\s+$/g, "");
    if (!directory) {
      document.getElementById("s0").textContent = "请选择安装位置。";
      dirInput.focus();
      return;
    }
    state.directory = directory;
    state.busy = true;
    btnInstall.disabled = true;
    document.getElementById("t1").textContent = state.upgrade ? "正在升级" : "正在安装";
    document.getElementById("s1").textContent = state.upgrade
      ? "正在安全替换主程序与设置界面，请稍候"
      : "正在准备程序文件与虚拟显示组件，请稍候";
    if (progNote) progNote.textContent = defaultProgNote();
    setProgress(0, state.upgrade ? "正在检查运行环境…" : "正在准备安装…");
    showStep(1);
    post("install", directory);
  };

  btnFinish.onclick = function () {
    if (state.busy) return;
    if (state.result === "installError") {
      renderInstall();
      return;
    }
    if (state.result === "reboot") {
      post("close");
      return;
    }
    state.busy = true;
    btnFinish.disabled = true;
    btnFinish.textContent = "正在启动…";
    post("finish");
  };

  if (btnLog) {
    btnLog.onclick = function () {
      if (state.busy || !state.hasLog) return;
      post("openLog");
    };
  }

  btnClose.onclick = function () {
    post("close");
  };

  function flashCloseHint() {
    if (btnClose.blockedTimer) window.clearTimeout(btnClose.blockedTimer);
    if (!btnClose.blockedOriginalTitle) {
      btnClose.blockedOriginalTitle = btnClose.getAttribute("title") || "关闭";
      btnClose.blockedOriginalLabel = btnClose.getAttribute("aria-label") || "";
    }
    btnClose.setAttribute("title", "安装进行中，完成前无法关闭");
    btnClose.setAttribute("aria-label", "安装进行中，完成前无法关闭");
    btnClose.classList.add("close-blocked");
    if (progNote && state.step === 1) {
      progNote.textContent = "安装进行中，完成前暂时无法关闭窗口";
    }
    btnClose.blockedTimer = window.setTimeout(function () {
      btnClose.blockedTimer = null;
      btnClose.setAttribute("title", btnClose.blockedOriginalTitle);
      if (btnClose.blockedOriginalLabel) {
        btnClose.setAttribute("aria-label", btnClose.blockedOriginalLabel);
      } else {
        btnClose.removeAttribute("aria-label");
      }
      btnClose.blockedOriginalTitle = null;
      btnClose.blockedOriginalLabel = null;
      btnClose.classList.remove("close-blocked");
      if (progNote && state.step === 1) {
        progNote.textContent = defaultProgNote();
      }
    }, 1800);
  }

  bridge.addEventListener("message", function (event) {
    var message = event.data;
    if (!message || typeof message !== "object") return;

    switch (message.kind) {
      case "init":
        state.upgrade = Boolean(message.upgrade);
        state.directory = String(message.directory || "");
        renderInstall();
        if (window.requestAnimationFrame) {
          window.requestAnimationFrame(function () {
            window.requestAnimationFrame(function () {
              post("painted");
            });
          });
        } else {
          post("painted");
        }
        break;
      case "directory":
        state.directory = String(message.value || "");
        dirInput.value = state.directory;
        break;
      case "progress":
        setProgress(message.percent, message.phase);
        break;
      case "installed":
        renderResult("success", "");
        break;
      case "reboot":
        renderResult("reboot", String(message.value || ""), {
          title: message.title ? String(message.title) : "",
          hasLog: Boolean(message.hasLog)
        });
        break;
      case "failed":
        renderResult("installError", String(message.value || ""), {
          title: message.title ? String(message.title) : "",
          hasLog: Boolean(message.hasLog)
        });
        break;
      case "finishError":
        renderResult("finishError", String(message.value || "启动程序失败，请重试。"), {
          title: message.title ? String(message.title) : "",
          hasLog: Boolean(message.hasLog)
        });
        break;
      case "closeDenied":
        flashCloseHint();
        break;
    }
  });

  post("ready");
})();
