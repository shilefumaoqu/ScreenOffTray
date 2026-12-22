"use strict";

const assert = require("node:assert/strict");
const { readFileSync } = require("node:fs");
const { join } = require("node:path");
const { runInNewContext } = require("node:vm");

class Element {
  constructor() {
    this.children = [];
    this.dataset = {};
    this.style = {};
    this.listeners = {};
    this.value = "";
    this.hidden = true;
    this.attributes = new Map();
    const classes = new Set();
    this.classList = {
      add: name => classes.add(name),
      remove: name => classes.delete(name),
      contains: name => classes.has(name),
      toggle(name, enabled = !classes.has(name)) {
        if (enabled) classes.add(name);
        else classes.delete(name);
        return enabled;
      }
    };
  }
  addEventListener(kind, callback) { this.listeners[kind] = callback; }
  append(...children) { this.children.push(...children); }
  replaceChildren(...children) { this.children = children; }
  closest() { return null; }
  querySelector() { return this.summary ||= new Element(); }
  querySelectorAll() { return []; }
  setAttribute(name, value) { this.attributes.set(name, String(value)); }
  getAttribute(name) { return this.attributes.get(name); }
}

const nodes = new Map(), messages = [];
const node = id => {
  if (!nodes.has(id)) nodes.set(id, new Element());
  return nodes.get(id);
};
const document = {
  documentElement: { dataset: { language: "zh-CN", surface: "settings" } },
  getElementById: node,
  createElement: () => new Element(),
  querySelector: node,
  querySelectorAll(selector) {
    if (selector === "[data-i18n]") localized++;
    if (selector === ".side-btn") return tabs;
    return selector === ".swatch-card" ? [darkSwatch] : [];
  },
  listeners: {},
  addEventListener(kind, callback) { this.listeners[kind] = callback; }
};
const tabs = ["general", "playback"].map(page => Object.assign(new Element(), { dataset: { page } }));
const darkSwatch = Object.assign(new Element(), { dataset: { preset: "dark-glass" } });
const webview = new Element();
webview.postMessage = message => messages.push(message);
let localized = 0;
runInNewContext(readFileSync(join(__dirname, "../app_main/ScreenOffTray.Settings/Template/Host.js"), "utf8"), {
  document, window: new Element(), chrome: { webview },
  i18n: { "zh-CN": {}, en: {} }, setTimeout: () => 1, clearTimeout() {},
  requestAnimationFrame() {}, confirm: () => { throw new Error("Unexpected discard confirmation"); }
});

const deliver = (Kind, values = {}) => webview.listeners.message({ data: { Kind, ...values } });
const path = "C:\\Fixture\\player.exe";
const other = "C:\\Fixture\\other.exe";
const initialForm = { Minutes: 3, Language: "zh-CN", LimitMinutes: 60 };
let state = {
  Applied: initialForm, Ready: true, AudioKnown: true,
  Whitelist: [path], Sources: [{ Path: path.toUpperCase(), Name: "Fixture Player", Whitelisted: true }],
  UpdatePhase: "downloading", UpdatePercent: 11, UpdateZh: "正在下载安装包… 11%"
};
const publish = changes => {
  state = { ...state, ...changes };
  deliver("state", { State: state });
};

publish({});
const sidebar = node("sidebarStatus"), progressTrack = node("updateProgressTrack");
assert.equal(sidebar.textContent, "屏幕已就绪");
assert.equal(sidebar.getAttribute("aria-label"), "屏幕已就绪");
assert.equal(progressTrack.classList.contains("visible"), true);
assert.match(node("stripSub").textContent, /已启用窗口位置恢复/);
assert.equal(node("stripBadge").textContent, "3 分钟自动关屏");
assert.equal(node("playingList").children.length, 0);
node("minUp").onclick();
assert.equal(node("stripBadge").textContent, "保存后 · 4 分钟");
assert.equal(node("stripBadge").title, "3 分钟自动关屏");
const badge = node("stripBadge");
// A progress-only packet may not even write a getter/setter-backed status node.
Object.defineProperty(badge, "textContent", {
  configurable: true, get: () => "保存后 · 4 分钟",
  set: () => assert.fail("Download progress repainted the status badge")
});
const updateButton = node("btnCheckUpdate");
Object.defineProperty(updateButton, "textContent", {
  configurable: true, set: () => assert.fail("Download progress repainted update controls")
});
publish({ Applied: { ...initialForm }, UpdatePercent: 77, UpdateZh: "正在下载安装包… 77%" });
assert.equal(node("updateProgressFill").style.width, "77%");
assert.equal(node("updateStatusLine").textContent, "正在下载安装包… 77%");
delete updateButton.textContent;
assert.equal(localized, 1);
delete badge.textContent;
publish({ UpdatePhase: "verifying" });
assert.equal(progressTrack.classList.contains("visible"), true);
publish({ UpdatePhase: "ready", UpdateAvailable: true, UpdateCanDownload: true });
assert.equal(progressTrack.classList.contains("visible"), false);
assert.equal(updateButton.textContent, "保存并重启更新");
assert.equal(node("updateManual").style.display, "inline-flex");
assert.equal(node("updateCancel").style.display, "none");
publish({ UpdatePhase: "downloading", UpdatePercent: 42 });
assert.equal(progressTrack.classList.contains("visible"), true);
assert.equal(node("updateCancel").style.display, "inline-flex");
assert.equal(node("updateManual").style.display, "inline-flex");
publish({ UpdatePhase: "cancelled" });
assert.equal(progressTrack.classList.contains("visible"), false);
publish({ UserPaused: true, AutoOffBlocked: true });
assert.equal(badge.textContent, "自动关屏已暂停");
publish({ UserPaused: false, AutoOffBlocked: false, Applied: { ...initialForm, Minutes: 8 } });
assert.equal(badge.textContent, "保存后 · 4 分钟");
assert.equal(badge.title, "8 分钟自动关屏");

deliver("playbackIcons", { Icons: { [path]: "cached" } });
tabs[1].onclick();
const playing = node("playingList"), allowlist = node("whitelistContainer");
const avatarOf = row => row.children[0].children[0];
assert.equal(avatarOf(playing.children[0]).children[0].src, "cached");
assert.equal(avatarOf(allowlist.children[0]).children[0].src, "cached");
node("whitelistSearch").value = "fixture player";
node("whitelistSearch").oninput();
const row = allowlist.children[0], sourceRow = playing.children[0];
const remove = row.children[1].children[0];
document.activeElement = remove;
node(".page-scroll").scrollTop = 42;
deliver("playbackIcons", { Icons: { [path]: "updated", [other]: "other" } });
assert.equal(allowlist.children[0], row);
assert.equal(playing.children[0], sourceRow);
assert.equal(document.activeElement, remove);
assert.equal(node("whitelistSearch").value, "fixture player");
assert.equal(node(".page-scroll").scrollTop, 42);
assert.equal(avatarOf(row).children[0].src, "updated");
assert.equal(avatarOf(sourceRow).children[0].src, "updated");

remove.listeners.click();
remove.listeners.click();
assert.equal(messages.filter(message => message.kind === "whitelistRemove").length, 1);
assert.equal(remove.disabled, true);
assert.match(node("playbackSummary").textContent, /正在保存白名单/);
assert.equal(node("btnWinClose").disabled, true);
publish({ SavingWhitelist: true });
deliver("whitelistBusy", { Flag: false });
assert.equal(remove.disabled, true);
publish({ SavingWhitelist: false });
assert.equal(remove.disabled, false);

remove.listeners.click();
deliver("error", { Error: "fixture write failed" });
deliver("whitelistBusy", { Flag: false });
assert.equal(node("toast").textContent, "fixture write failed");
assert.equal(node("btnWinClose").disabled, false);
remove.listeners.click();
deliver("whitelistBusy", { Flag: true });
const beforeReconnect = messages.filter(message => message.kind === "whitelistRemove").length;
deliver("reconnected");
assert.equal(node("btnWinClose").disabled, true);
assert.equal(remove.disabled, true);
remove.listeners.click();
assert.equal(messages.filter(message => message.kind === "whitelistRemove").length, beforeReconnect);
deliver("whitelistBusy", { Flag: false });
assert.equal(remove.disabled, false);
assert.equal(node("btnWinClose").disabled, false);

tabs[0].onclick();
publish({ Whitelist: [other] });
assert.equal(allowlist.children[0], row);
node("whitelistSearch").value = "";
deliver("restorePresentation", { Snapshot: { Page: "playback", Draft: { Minutes: 5, Language: "en" } } });
assert.equal(avatarOf(allowlist.children[0]).children[0].src, "other");
assert.equal(badge.textContent, "After saving · 5 min");
assert.equal(localized, 2);
state = { ...state, Applied: { ...initialForm, Minutes: 5, Language: "en" } };
deliver("saved", { Values: state.Applied });
assert.equal(badge.textContent, "Auto off · 5 min");
assert.equal(sidebar.textContent, "Ready");
assert.equal(sidebar.title, "Screen ready");
assert.equal(sidebar.getAttribute("aria-label"), "Screen ready");
assert.equal(node("stripTitle").textContent, "Screen ready");
publish({ UpdatePhase: "ready" });
assert.equal(updateButton.textContent, "Save & restart");
assert.equal(updateButton.title, "Save and restart to update");
assert.equal(updateButton.getAttribute("aria-label"), "Save and restart to update");
assert.equal(updateButton.disabled, false);
node("releaseHistoryData").textContent = "[]";
const historyToggle = node("releaseHistoryToggle");
historyToggle.listeners.click();
assert.equal(historyToggle.getAttribute("aria-expanded"), "true");
assert.equal(updateButton.textContent, "Save & restart");
historyToggle.listeners.click();
assert.equal(historyToggle.getAttribute("aria-expanded"), "false");
assert.equal(updateButton.textContent, "Save & restart");
publish({ UpdatePhase: "verifying" });
assert.equal(updateButton.textContent, "Download update");
assert.equal(updateButton.title, "");
assert.equal(updateButton.getAttribute("aria-label"), "Download update");
assert.equal(updateButton.disabled, true);
publish({ Ready: false, Checking: true, StatusEn: "Checking displays…" });
assert.equal(sidebar.textContent, "Checking");
assert.equal(node("stripTitle").textContent, "Checking displays…");
// A phase change can arrive while the general title and aggregate working flag stay the same.
publish({ Checking: false, Preparing: true });
assert.equal(sidebar.textContent, "Preparing");
assert.equal(sidebar.getAttribute("aria-label"), "Checking displays…");
publish({ Preparing: false, Settling: true });
assert.equal(sidebar.textContent, "Checking");
publish({ Settling: false, StatusEn: "Screen-off paused after display change" });
assert.equal(sidebar.textContent, "Not ready");
assert.equal(sidebar.title, state.StatusEn);
assert.equal(sidebar.getAttribute("aria-label"), state.StatusEn);
assert.equal(node("stripTitle").textContent, state.StatusEn);
node("btnWinClose").onclick();
assert.equal(messages.at(-1).kind, "close");

const escapedPath = "C:" + "\\".repeat(8250) + "player.exe";
assert.ok(escapedPath.length < 16384);
assert.ok(JSON.stringify({ kind: "whitelistRemove", value: escapedPath }).length > 16384);
publish({ Whitelist: [escapedPath, other] });
const removeButton = entry => entry.children[1].children[0];
const malformedRemove = removeButton(allowlist.children[0]);
const validRemove = removeButton(allowlist.children[1]);
const toast = node("toast"), closeButton = node("btnWinClose");
const escape = () => document.listeners.keydown({ key: "Escape" });
const messageCount = messages.length;
malformedRemove.listeners.click();
assert.equal(messages.length, messageCount);
assert.match(toast.textContent, /path is too long/i);
assert.equal(toast.classList.contains("show"), true);
assert.equal(malformedRemove.disabled, false);
assert.equal(closeButton.disabled, false);
escape();
assert.equal(messages.at(-1).kind, "close");

const postMessage = webview.postMessage;
webview.postMessage = message => {
  if (message.kind === "whitelistRemove") throw new Error("fixture failed to send");
  postMessage(message);
};
const beforeFailedSend = messages.length;
validRemove.listeners.click();
assert.equal(messages.length, beforeFailedSend);
assert.match(toast.textContent, /Could not send the allowlist change/);
assert.equal(toast.classList.contains("show"), true);
assert.equal(validRemove.disabled, false);
assert.equal(closeButton.disabled, false);
closeButton.onclick();
assert.equal(messages.at(-1).kind, "close");

webview.postMessage = postMessage;
validRemove.listeners.click();
assert.equal(messages.at(-1).kind, "whitelistRemove");
assert.equal(messages.at(-1).value, other);
assert.equal(closeButton.disabled, true);
publish({ SavingWhitelist: true });
deliver("whitelistBusy", { Flag: false });
const duringBackendSave = messages.length;
escape();
closeButton.onclick();
assert.equal(messages.length, duringBackendSave);
assert.equal(closeButton.disabled, true);
publish({ SavingWhitelist: false });
assert.equal(closeButton.disabled, false);
escape();
assert.equal(messages.at(-1).kind, "close");

publish({ Applied: { ...state.Applied, Language: "zh-CN" } });
removeButton(allowlist.children[0]).listeners.click();
assert.match(toast.textContent, /路径过长/);
webview.postMessage = message => {
  if (message.kind === "whitelistRemove") throw new Error("fixture failed to send");
  postMessage(message);
};
removeButton(allowlist.children[1]).listeners.click();
assert.match(toast.textContent, /未能提交白名单更改，请重试/);
assert.equal(closeButton.disabled, false);

const beforeSave = { ...state.Applied, InterfaceTheme: "light-glass" };
publish({ Applied: beforeSave });
node("minUp").onclick();
darkSwatch.onclick();
const save = node("btnSave");
save.onclick();
assert.equal(messages.at(-1).kind, "save");
assert.equal(messages.at(-1).value.Minutes, beforeSave.Minutes + 1);
assert.equal(messages.at(-1).value.InterfaceTheme, "dark-glass");
deliver("busy", { Flag: true });
publish({ Saving: true, Applied: { ...beforeSave, InterfaceTheme: "dark-glass" } });
publish({ Saving: false, Applied: beforeSave });
deliver("error", { Error: "fixture settings write failed" });
deliver("busy", { Flag: false });
assert.equal(node("desktop").dataset.color, "dark", "Failed save must keep the draft theme");
assert.equal(node("minInput").value, beforeSave.Minutes + 1);
assert.equal(save.disabled, false);

publish({ Applied: { ...beforeSave, LimitMinutes: 75 } });
assert.equal(node("limitInput").value, 75);
save.onclick();
const retry = messages.at(-1);
assert.equal(retry.kind, "save");
assert.equal(retry.value.Minutes, beforeSave.Minutes + 1);
assert.equal(retry.value.InterfaceTheme, "dark-glass");
assert.equal(retry.value.LimitMinutes, 75);
deliver("busy", { Flag: true });
publish({ Saving: true, Applied: { ...state.Applied, InterfaceTheme: retry.value.InterfaceTheme } });
publish({ Saving: false, Applied: { ...retry.value } });
deliver("saved", { Values: state.Applied });
deliver("busy", { Flag: false });
assert.equal(node("desktop").dataset.color, "dark");
assert.equal(save.disabled, true);
assert.equal(node("saveBar").classList.contains("visible"), false);
assert.equal(toast.textContent, "设置已保存");
node("minUp").onclick();
publish({ Applied: { ...state.Applied, InterfaceTheme: "light-glass" } });
assert.equal(node("desktop").dataset.color, "light");
assert.equal(node("minInput").value, beforeSave.Minutes + 2);

webview.postMessage = postMessage;
const pendingRemove = removeButton(allowlist.children[1]);
pendingRemove.listeners.click();
publish({ SavingWhitelist: true });
assert.equal(closeButton.disabled, true);
deliver("disconnect");
assert.equal(closeButton.disabled, false);
assert.equal(pendingRemove.disabled, true);

console.log("Template Host isolation checks passed.");
