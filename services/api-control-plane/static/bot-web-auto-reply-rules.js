(() => {
  const IDS = {
    enabled: "autoReplyRulesEnabled",
    manual: "manualHandoffKeywords",
    confirm: "manualConfirmKeywords",
    workEnabled: "workHoursEnabled",
    start: "workStartTime",
    end: "workEndTime",
    mode: "offHoursReplyMode",
    fixed: "offHoursFixedText",
    orderEnabled: "orderPlacedReplyEnabled",
    orderMode: "orderPlacedReplyMode",
    orderText: "orderPlacedReplyText",
    orderTimeout: "orderPlacedApiTimeoutSeconds",
    orderDelay: "orderPlacedReplyDelaySeconds",
    knowledgeDelay: "knowledgeDirectReplyDelaySeconds",
    firstInquiryDelay: "firstInquiryFixedReplyDelaySeconds",
    delayHint: "replyDelaySyncHint",
    orderHint: "orderPlacedReplySyncHint",
    save: "saveAutoReplyRulesBtn",
    hint: "autoReplyRulesHint"
  };
  const ORDER_CONTROL_IDS = [IDS.orderEnabled, IDS.orderMode, IDS.orderText, IDS.orderTimeout];
  const DELAY_CONTROL_IDS = [IDS.knowledgeDelay, IDS.firstInquiryDelay, IDS.orderDelay];
  let rulesState = null;
  let rulesTimer = null;
  let loading = false;

  function addStyles() {
    if (document.getElementById("botWebAutoReplyRulesStyle")) return;
    const style = document.createElement("style");
    style.id = "botWebAutoReplyRulesStyle";
    style.textContent = `
      .rule-field{display:block;margin:14px 0}.rule-field>span{display:block;font-weight:600;margin-bottom:6px}.rule-field small{display:block;color:#667085;margin-top:5px;line-height:1.5}.rule-field textarea,.rule-field input[type=time],.rule-field input[type=number],.rule-field select{width:100%;box-sizing:border-box;border:1px solid #d0d5dd;border-radius:9px;background:#fff;padding:10px;font:inherit}.rule-field textarea{min-height:76px;resize:vertical}.rule-field input:disabled,.rule-field select:disabled,.rule-field textarea:disabled{background:#f2f4f7;color:#667085}.rule-times{display:grid;grid-template-columns:1fr 1fr;gap:10px}.rule-subtitle{margin:18px 0 4px;font-size:14px;color:#344054}.rule-sync-meta{margin-top:10px;color:#667085;font-size:13px;line-height:1.5}.rule-inline-hint{margin:8px 0 14px;padding:10px 12px;border-radius:8px;background:#f8fafc;color:#475467;font-size:13px;line-height:1.55}
      @media(max-width:520px){.rule-times{grid-template-columns:1fr}}
    `;
    document.head.appendChild(style);
  }

  function ensurePanel() {
    if ($("autoReplyRulesPanel")) return;
    const page = $("page-settings");
    if (!page) return;
    addStyles();
    const panel = document.createElement("section");
    panel.id = "autoReplyRulesPanel";
    panel.className = "panel settings-panel";
    panel.innerHTML = `
      <h3>自动回复规则</h3>
      <p class="rule-sync-meta">仅同步非敏感规则字段。Webhook、邮箱密码、下单接口地址与 Token 等仍只保存在 Windows 本机。</p>
      <label class="switch-row"><span><strong>启用风险关键词自动处理</strong><small>命中下方关键词后由Knowledge V2和AI自动答复；敏感信息关键词触发隐私保护，不等待人工审批。</small></span><input id="${IDS.enabled}" type="checkbox"></label>
      <label class="rule-field"><span>AI重点自动处理关键词</span><textarea id="${IDS.manual}" maxlength="2000" placeholder="退款,投诉,差评"></textarea><small>命中后继续常规Knowledge V2检索和AI答复，不阻断自动发送。</small></label>
      <label class="rule-field"><span>敏感信息保护关键词</span><textarea id="${IDS.confirm}" maxlength="2000" placeholder="手机号,地址,验证码"></textarea><small>自动保护隐私、限制未经核实的事实承诺，不要求人工确认。</small></label>
      <h4 class="rule-subtitle">自动答复时段与固定兜底</h4>
      <label class="switch-row"><span><strong>启用时段策略（不关闭自动答复）</strong><small>支持跨夜，例如 18:00–09:00。</small></span><input id="${IDS.workEnabled}" type="checkbox"></label>
      <div class="rule-times">
        <label class="rule-field"><span>上班时间</span><input id="${IDS.start}" type="time" step="60"></label>
        <label class="rule-field"><span>下班时间</span><input id="${IDS.end}" type="time" step="60"></label>
      </div>
      <label class="rule-field"><span>非工作时段答复方式</span><select id="${IDS.mode}"><option value="AI告知下班时间">AI 智能自动答复</option><option value="固定预设答案">固定预设答案</option></select></label>
      <label id="offHoursFixedTextRow" class="rule-field"><span>下班固定回复</span><textarea id="${IDS.fixed}" maxlength="3000" placeholder="请输入下班后的固定回复"></textarea><small>仅在选择“固定预设答案”时使用。</small></label>

      <h4 class="rule-subtitle">买家下单后自动发送</h4>
      <div id="${IDS.orderHint}" class="rule-inline-hint">等待 Windows Bot 上报本机下单回复设置。</div>
      <label class="switch-row"><span><strong>启用下单后自动回复</strong><small>订单创建/付款事件确认后，按 Windows 现有订单规则优先发送。</small></span><input id="${IDS.orderEnabled}" type="checkbox"></label>
      <label class="rule-field"><span>下单回复方式</span><select id="${IDS.orderMode}"><option value="固定预设答案">固定预设答案</option><option value="调用HTTP接口">调用 HTTP 接口（使用 Windows 本机既有地址/Token）</option></select><small>手机端不会显示或修改 HTTP 地址、Bearer Token；切换到 HTTP 模式时只使用 Windows 本机已配置的接口。</small></label>
      <label class="rule-field"><span>固定预设 / HTTP 失败兜底文本</span><textarea id="${IDS.orderText}" maxlength="5000" placeholder="支持 Windows 现有订单模板占位符"></textarea><small>HTTP 模式接口失败时也会使用此文本兜底；接口地址和 Token 不会上传到 Web。</small></label>
      <label class="rule-field"><span>HTTP 超时（秒）</span><input id="${IDS.orderTimeout}" type="number" min="3" max="60" step="1"><small>仅调整超时时间，不改变接口目标或认证信息。</small></label>

      <h4 class="rule-subtitle">自动回复独立发送延迟</h4>
      <div id="${IDS.delayHint}" class="rule-inline-hint">等待 Windows Bot 上报三项独立延迟配置。</div>
      <div class="rule-times">
        <label class="rule-field"><span>Knowledge V2 知识库直答延迟（秒）</span><input id="${IDS.knowledgeDelay}" type="number" min="0" max="300" step="1" value="3"><small>仅本地知识库高置信直答生效；AI 生成回复不使用此延迟。</small></label>
        <label class="rule-field"><span>首条咨询固定回复延迟（秒）</span><input id="${IDS.firstInquiryDelay}" type="number" min="0" max="300" step="1" value="0"><small>仅作用于首条咨询固定答案。</small></label>
        <label class="rule-field"><span>下单后自动回复延迟（秒）</span><input id="${IDS.orderDelay}" type="number" min="0" max="300" step="1" value="0"><small>仅作用于下单后固定/HTTP回复，不改变订单事件防重。</small></label>
      </div>

      <button id="${IDS.save}" class="primary wide" type="button">保存并下发自动回复规则</button>
      <div id="${IDS.hint}" class="hint"></div>
    `;
    const info = $("clientInfo");
    const infoPanel = info && info.closest ? info.closest("section.panel") : null;
    if (infoPanel && infoPanel.parentNode === page) page.insertBefore(panel, infoPanel);
    else page.appendChild(panel);
    $(IDS.mode).addEventListener("change", renderMode);
    $(IDS.orderMode).addEventListener("change", renderOrderMode);
    $(IDS.save).addEventListener("click", saveRules);
  }

  function renderMode() {
    const row = $("offHoursFixedTextRow");
    if (!row || !$(IDS.mode)) return;
    row.classList.toggle("hidden", $(IDS.mode).value !== "固定预设答案");
  }

  function renderOrderMode() {
    const text = $(IDS.orderText);
    if (!text || !$(IDS.orderMode)) return;
    text.placeholder = $(IDS.orderMode).value === "调用HTTP接口"
      ? "接口失败时使用的固定兜底文本（可留空）"
      : "请输入下单后固定回复；支持 Windows 现有订单模板占位符";
  }

  function orderRulesReady() {
    return !!(rulesState && Number(rulesState.settings_schema_version || 0) >= 2 && rulesState.order_rules_ready !== false);
  }

  function setOrderControlsReady(ready) {
    ORDER_CONTROL_IDS.forEach(id => {
      const el = $(id);
      if (el) el.disabled = !ready;
    });
    const hint = $(IDS.orderHint);
    if (!hint) return;
    hint.textContent = ready
      ? "下单回复字段已由新版 Windows Bot 上报并建立本机基线。HTTP 地址和 Token 始终仅保存在 Windows 本机。"
      : "等待支持本批字段的新版 Windows Bot 首次上报；在此之前不会用服务端默认值覆盖本机下单回复设置。";
  }

  function delayRulesReady() {
    return !!(rulesState && Number(rulesState.settings_schema_version || 0) >= 3 && rulesState.delay_rules_ready !== false);
  }

  function setDelayControlsReady(ready) {
    DELAY_CONTROL_IDS.forEach(id => {
      const el = $(id);
      if (el) el.disabled = !ready;
    });
    const hint = $(IDS.delayHint);
    if (!hint) return;
    hint.textContent = ready
      ? "三项发送延迟已由新版 Windows Bot 建立店铺级同步基线，范围均为 0-300 秒。"
      : "等待支持三项独立延迟的新版本 Windows Bot 首次上报；在此之前不会用云端默认值覆盖本机设置。";
  }
  function setForm(desired) {
    if (!desired) return;
    $(IDS.enabled).checked = desired.auto_reply_rules_enabled !== false;
    $(IDS.manual).value = desired.manual_handoff_keywords || "";
    $(IDS.confirm).value = desired.manual_confirm_keywords || "";
    $(IDS.workEnabled).checked = desired.work_hours_enabled !== false;
    $(IDS.start).value = desired.work_start_time || "09:00";
    $(IDS.end).value = desired.work_end_time || "18:00";
    $(IDS.mode).value = desired.off_hours_reply_mode === "固定预设答案" ? "固定预设答案" : "AI告知下班时间";
    $(IDS.fixed).value = desired.off_hours_fixed_text || "";
    $(IDS.orderEnabled).checked = desired.order_placed_reply_enabled === true;
    $(IDS.orderMode).value = desired.order_placed_reply_mode === "调用HTTP接口" ? "调用HTTP接口" : "固定预设答案";
    $(IDS.orderText).value = desired.order_placed_reply_text || "";
    $(IDS.orderTimeout).value = String(Number(desired.order_placed_api_timeout_seconds || 3));
    $(IDS.knowledgeDelay).value = String(Number(desired.knowledge_direct_reply_delay_seconds ?? 3));
    $(IDS.firstInquiryDelay).value = String(Number(desired.first_inquiry_fixed_reply_delay_seconds ?? 0));
    $(IDS.orderDelay).value = String(Number(desired.order_placed_reply_delay_seconds ?? 0));
    renderMode();
    renderOrderMode();
  }

  function renderState() {
    ensurePanel();
    if (!rulesState || !$(IDS.hint)) return;
    setOrderControlsReady(orderRulesReady());
    setDelayControlsReady(delayRulesReady());
    const save = $(IDS.save);
    if (!rulesState.initialized) {
      save.disabled = true;
      $(IDS.hint).innerHTML = `${badge("等待首次同步","warn")}<span style="margin-left:8px">先等待 Windows Bot 上报当前本地规则；升级不会用服务端默认值覆盖现有规则。</span>`;
      return;
    }
    save.disabled = false;
    const revision = Number(rulesState.revision || 0);
    const applied = Number(rulesState.applied_revision || 0);
    const error = String(rulesState.last_error || "").trim();
    let label = "应用成功", kind = "good", detail = `Windows Bot 已确认规则版本 ${applied}`;
    if (error && applied < revision) {
      label = "应用失败"; kind = "bad"; detail = `${error} · 目标版本 ${revision} · 已应用 ${applied}`;
    } else if (!rulesState.online && applied < revision) {
      label = "已保存 · 等待上线"; kind = "warn"; detail = `规则版本 ${revision} 已保存在服务端，Windows Bot 上线后自动下发`;
    } else if (applied < revision) {
      label = "等待 Windows 确认"; kind = "warn"; detail = `规则版本 ${revision} 已下发，Windows 当前已确认 ${applied}`;
    }
    const conflicts = Array.isArray(rulesState.conflicts) ? rulesState.conflicts.filter(x => !x.resolved) : [];
    const conflictDetails = conflicts.length
      ? `<details class="rule-conflict-details"><summary>查看 ${conflicts.length} 处同步冲突副本（本地与云端内容均已保留）</summary><pre>${esc(JSON.stringify(conflicts,null,2))}</pre></details>`
      : "";
    $(IDS.hint).innerHTML = `${badge(label,kind)}<span style="margin-left:8px">${esc(detail)}</span>`
      + (conflicts.length ? `<div class="rule-inline-hint">检测到同字段并发修改。云端待应用版本优先，未选中的本地值已保存在下方冲突副本中。</div>${conflictDetails}` : "");
  }

  async function refreshRules(showError = false) {
    if (loading) return;
    loading = true;
    try {
      const next = await api("/api/bot-web/auto-reply-rules");
      const first = !rulesState
        || Number(next.revision || 0) !== Number(rulesState.revision || 0)
        || Number(next.settings_schema_version || 0) !== Number(rulesState.settings_schema_version || 0);
      rulesState = next;
      ensurePanel();
      if (first || document.activeElement === document.body) setForm(next.desired || {});
      renderState();
    } catch (err) {
      if (showError && err.message !== "登录已失效") toast(err.message);
    } finally {
      loading = false;
    }
  }

  async function saveRules() {
    if (!rulesState || !rulesState.initialized) {
      toast("请先等待 Windows Bot 完成首次规则同步");
      return;
    }
    const data = {
      auto_reply_rules_enabled: $(IDS.enabled).checked,
      manual_handoff_keywords: $(IDS.manual).value.trim(),
      manual_confirm_keywords: $(IDS.confirm).value.trim(),
      work_hours_enabled: $(IDS.workEnabled).checked,
      work_start_time: $(IDS.start).value || "09:00",
      work_end_time: $(IDS.end).value || "18:00",
      off_hours_reply_mode: $(IDS.mode).value,
      off_hours_fixed_text: $(IDS.fixed).value.trim()
    };
    if (data.off_hours_reply_mode === "固定预设答案" && !data.off_hours_fixed_text) {
      toast("固定预设答案不能为空");
      return;
    }
    if (orderRulesReady()) {
      const timeout = Number($(IDS.orderTimeout).value || 3);
      if (!Number.isInteger(timeout) || timeout < 3 || timeout > 60) {
        toast("下单 HTTP 超时必须是 3-60 秒整数");
        return;
      }
      data.order_placed_reply_enabled = $(IDS.orderEnabled).checked;
      data.order_placed_reply_mode = $(IDS.orderMode).value;
      data.order_placed_reply_text = $(IDS.orderText).value.trim();
      data.order_placed_api_timeout_seconds = timeout;
      if (data.order_placed_reply_enabled && data.order_placed_reply_mode === "固定预设答案" && !data.order_placed_reply_text) {
        toast("启用下单固定预设回复时，回复内容不能为空");
        return;
      }
    }
    if (delayRulesReady()) {
      const delays = [
        ["knowledge_direct_reply_delay_seconds", IDS.knowledgeDelay, "知识库直答"],
        ["first_inquiry_fixed_reply_delay_seconds", IDS.firstInquiryDelay, "首条咨询"],
        ["order_placed_reply_delay_seconds", IDS.orderDelay, "下单后自动回复"]
      ];
      for (const [key, id, label] of delays) {
        const value = Number($(id).value);
        if (!Number.isInteger(value) || value < 0 || value > 300) {
          toast(label + "延迟必须是 0-300 秒整数");
          return;
        }
        data[key] = value;
      }
    }
    const button = $(IDS.save);
    button.disabled = true;
    try {
      rulesState = await api("/api/bot-web/auto-reply-rules", { method: "PUT", body: JSON.stringify({ ...data, expected_revision: Number(rulesState.revision || 0) }) });
      setForm(rulesState.desired || data);
      renderState();
      toast("自动回复规则已保存，等待 Windows Bot 确认应用");
    } catch (err) {
      toast(err.status === 409 ? "自动回复规则已在云端更新，本次修改未覆盖；请刷新核对后再保存。" : err.message);
    } finally {
      button.disabled = false;
    }
  }

  function stopTimer() {
    if (rulesTimer) clearInterval(rulesTimer);
    rulesTimer = null;
  }

  function startTimer() {
    stopTimer();
    ensurePanel();
    refreshRules(false);
    rulesTimer = setInterval(() => {
      if (!$("appView").classList.contains("hidden")) refreshRules(false);
    }, 2500);
  }

  const baseShowLogin = showLogin;
  showLogin = function () {
    stopTimer();
    rulesState = null;
    baseShowLogin();
  };

  const baseShowApp = showApp;
  showApp = function (name) {
    baseShowApp(name);
    startTimer();
  };

  const baseRenderSettings = renderSettings;
  renderSettings = function () {
    baseRenderSettings();
    ensurePanel();
    renderState();
  };

  ensurePanel();
  if (!$("appView").classList.contains("hidden")) startTimer();
})();
