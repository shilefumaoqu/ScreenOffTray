(function () {
  "use strict";

  var bridge = window.chrome && window.chrome.webview;
  if (!bridge) return;

  document.documentElement.dataset.surface = "installer";

  var card = document.getElementById("cardWin");
  var dirInput = document.getElementById("dirInput");
  var btnBrowse = document.getElementById("btnBrowse");
  var btnInstall = document.getElementById("btnInstall");
  var btnFinish = document.getElementById("btnFinish");
  var btnClose = document.getElementById("btnClose");
  var doneSeal = document.getElementById("doneSeal");
  var sealSvg = document.getElementById("sealSvg");
  var state = {
    upgrade: false,
    directory: dirInput.value,
    step: 0,
    result: "",
    busy: false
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

  function setSeal(warning) {
    doneSeal.className = warning ? "status-seal warn" : "status-seal";
    sealSvg.innerHTML = warning
      ? '<line x1="12" y1="8" x2="12" y2="13"/><circle cx="12" cy="17" r="1" fill="#FFFFFF" stroke="none"/>'
      : '<polyline points="20 6 9 17 4 12"/>';
  }

  function renderInstall() {
    state.busy = false;
    state.result = "";
    card.className = "card-win";
    dirInput.value = state.directory;
    dirInput.readOnly = state.upgrade;
    btnBrowse.disabled = state.upgrade;
    btnBrowse.textContent = state.upgrade ? "已锁定" : "更改";
    document.getElementById("t0").textContent = state.upgrade ? "升级 ScreenOffTray" : "ScreenOffTray";
    document.getElementById("s0").textContent = state.upgrade
      ? "保留现有显示驱动与全部个人设置"
      : "只熄屏省电与防烧屏，下载和后台任务照常运行";
    btnInstall.disabled = false;
    btnInstall.textContent = state.upgrade ? "立即升级" : "立即安装";
    showStep(0);
  }

  function renderResult(kind, message) {
    state.busy = false;
    state.result = kind;
    state.step = 2;

    if (kind === "success" || kind === "finishError") {
      card.className = "card-win state-done";
      setSeal(false);
      document.getElementById("t2").textContent = state.upgrade ? "升级完成" : "已准备就绪";
      document.getElementById("s2").textContent = kind === "finishError"
        ? message
        : state.upgrade
          ? "原有显示驱动、白名单与外观设置均已保留"
          : "点击下方按钮自动检查显示器并启动；单屏自动匹配，期间可能短暂闪屏";
      btnFinish.textContent = kind === "finishError"
        ? "重试启动"
        : state.upgrade ? "完成并启动" : "完成并配置";
    } else if (kind === "reboot") {
      card.className = "card-win state-warn";
      setSeal(true);
      document.getElementById("t2").textContent = "请重启电脑";
      document.getElementById("s2").textContent = "显示驱动需手动重启后生效，重启后再次运行安装包即可完成检查";
      btnFinish.textContent = "知道了";
    } else {
      card.className = "card-win state-warn";
      setSeal(true);
      document.getElementById("t2").textContent = state.upgrade ? "升级未完成" : "安装未完成";
      document.getElementById("s2").textContent = message || "安装程序未能完成，请返回后重试。";
      btnFinish.textContent = "返回重试";
    }

    btnFinish.disabled = false;
    showStep(2);
  }

  btnBrowse.onclick = function () {
    if (state.upgrade || state.step !== 0 || state.busy) return;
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
    setProgress(0, "正在开始安装…");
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
    post("finish", state.directory);
  };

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
        renderResult("reboot", "");
        break;
      case "failed":
        renderResult("installError", String(message.value || ""));
        break;
      case "finishError":
        renderResult("finishError", String(message.value || "启动程序失败，请重试。"));
        break;
      case "closeDenied":
        flashCloseHint();
        break;
    }
  });

  post("ready");
})();
