titles["message-traces"]=["消息处理日志","按北京时间日期查看买家完整处理链路，支持单条导出、按时间范围或会话条数批量导出消息记录包。"];

const previousRefreshCurrent=refreshCurrent;
refreshCurrent=async function(){
  if(state.currentPage==="message-traces"){
    try{await loadMessageTraces()}catch(err){console.warn(err)}
    return;
  }
  return previousRefreshCurrent();
};

function traceStatusKind(value){
  value=String(value||"").toLowerCase();
  if(value==="success"||value==="ready")return "good";
  if(value==="failed")return "bad";
  if(value==="cancelled")return "warn";
  if(value==="processing")return "blue";
  return "gray";
}

function traceStageName(value){
  const map={
    message_received:"收到买家消息",
    answer_generation_started:"开始获取答案",
    answer_ready:"答案生成完成",
    delivery_confirmed:"发送确认",
    bot_reply_sent:"Bot实际发送回复",
    bot_reply_content_part:"Bot回复内容续段",
    delivery_failed:"发送失败",
    manual_intervention:"人工介入",
    manual_reply_observed:"观察到人工客服回复",
    processing_failed:"处理失败"
  };
  return map[value]||value||"-";
}

function traceQuery(){
  const query=new URLSearchParams();
  const fields=[
    ["client_id","traceClientId"],
    ["shop_id","traceShopId"],
    ["seller","traceSeller"],
    ["buyer","traceBuyer"],
    ["status","traceStatus"],
    ["trace_id","traceId"]
  ];
  fields.forEach(([key,id])=>{
    const el=$(id);const value=el?String(el.value||"").trim():"";
    if(value)query.set(key,value);
  });
  query.set("limit","500");
  return query.toString();
}

function ensureTraceExportControls(){
  if($("traceExportWindow")&&$("traceExportMode")&&$("traceExportCount"))return;
  const table=$("messageTraceTable");
  const panel=table&&table.closest?table.closest(".panel"):null;
  const actions=panel&&panel.querySelector?panel.querySelector(".actions"):null;
  if(!actions)return;
  const wrap=document.createElement("span");
  wrap.style.display="inline-flex";
  wrap.style.gap="8px";
  wrap.style.alignItems="center";
  wrap.style.flexWrap="wrap";
  wrap.innerHTML='<span class="hint">批量导出</span><select id="traceExportMode" style="width:auto" onchange="syncTraceExportMode()"><option value="time">按时间范围</option><option value="count">按会话条数</option></select><select id="traceExportWindow" style="width:auto"><option value="2h">2小时</option><option value="6h">6小时</option><option value="1d" selected>1天</option><option value="3d">3天</option><option value="7d">7天</option><option value="14d">14天</option></select><input id="traceExportCount" type="number" min="1" max="500" value="100" aria-label="导出会话条数" title="按最近更新的会话记录条数导出，最多500条" style="display:none;width:84px"><button class="primary" type="button" onclick="exportMessageConversationPackages()">导出消息记录包</button><button id="traceExportAllCsvButton" class="secondary" type="button" onclick="exportMessageConversations()">导出所有买家 CSV</button>';
  actions.appendChild(wrap);
  syncTraceExportMode();
}

function syncTraceExportMode(){
  const mode=$("traceExportMode");
  const isCount=mode&&mode.value==="count";
  const windowEl=$("traceExportWindow");
  const countEl=$("traceExportCount");
  const csvButton=$("traceExportAllCsvButton");
  if(windowEl)windowEl.style.display=isCount?"none":"";
  if(countEl)countEl.style.display=isCount?"":"none";
  if(csvButton)csvButton.style.display=isCount?"none":"";
}

async function loadMessageTraces(){
  const box=$("messageTraceTable");
  if(!box)return;
  ensureTraceExportControls();
  box.innerHTML=`<div class="empty">正在按买家和日期整理消息处理日志...</div>`;
  try{
    const rows=await api("/api/admin/message-processing-conversations?"+traceQuery());
    state.messageTraces=rows;
    if(!rows.length){box.innerHTML=`<div class="empty">暂无符合条件的买家会话处理日志。新版 Windows Bot 在线后会自动上报。</div>`;return;}
    box.innerHTML=`<table><thead><tr><th>日期 / 最近处理</th><th>客户端 / 店铺</th><th>客服 → 买家</th><th>链路 / 事件</th><th>成功 / 失败</th><th>最新状态</th><th>最新摘要</th><th>详情</th></tr></thead><tbody>${rows.map((r,index)=>`<tr>
    <td><strong>${esc(r.conversation_date||"-")}</strong><div class="hint">${esc(cnTime(r.last_at||r.first_at,""))}</div></td>
    <td><strong>${esc(r.client_name||("#"+r.client_id))}</strong><div class="hint">${esc(r.shop_key||"-")}</div></td>
    <td>${esc(r.seller||"-")}<div class="hint">→ ${esc(r.buyer||"-")}</div></td>
    <td>${esc(String(r.trace_count||0))} 条链路<div class="hint">${esc(String(r.event_count||0))} 个处理事件</div></td>
    <td>${esc(String(r.success_count||0))} / ${esc(String(r.failed_count||0))}</td>
    <td>${badge(r.latest_status||"-",traceStatusKind(r.latest_status))}<div class="hint">${esc(traceStageName(r.latest_stage))}</div></td>
    <td><strong>${esc(r.latest_summary||"-")}</strong>${r.latest_detail?`<div class="hint">${esc(r.latest_detail)}</div>`:""}</td>
    <td><div style="display:inline-flex;gap:6px;white-space:nowrap"><button class="primary" type="button" onclick="viewMessageConversation(${index})">查看</button><button class="secondary" type="button" onclick="exportMessageConversation(${index})">导出</button></div></td>
  </tr>`).join("")}</tbody></table>`;
  }catch(err){
    const message=err&&err.message?err.message:String(err||"未知错误");
    box.innerHTML=`<div class="empty">查询消息处理日志失败：${esc(message)}<div class="actions" style="justify-content:center;margin-top:12px"><button class="secondary" onclick="loadMessageTraces()">重试</button></div></div>`;
    throw err;
  }
}

function ensureTraceDetailDialog(){
  let dialog=$("messageTraceDetailDialog");
  if(dialog)return dialog;
  dialog=document.createElement("dialog");
  dialog.id="messageTraceDetailDialog";
  dialog.className="modal";
  dialog.style.width="min(1320px,96vw)";
  dialog.style.maxWidth="96vw";
  dialog.style.maxHeight="90vh";
  dialog.style.overflow="auto";
  dialog.innerHTML=`<div style="width:100%;max-width:100%;min-width:0;box-sizing:border-box"><div class="modal-head"><div><h2 id="messageTraceDetailTitle">买家消息处理详情</h2><p id="messageTraceDetailSubtitle"></p></div><button class="icon-btn" type="button" onclick="document.getElementById('messageTraceDetailDialog').close()">×</button></div><div id="messageTraceDetailBody" style="min-width:0"><div class="empty">正在加载...</div></div><div class="modal-actions"><button class="secondary" type="button" onclick="document.getElementById('messageTraceDetailDialog').close()">关闭</button></div></div>`;
  document.body.appendChild(dialog);
  return dialog;
}

async function viewMessageConversation(index){
  const row=(state.messageTraces||[])[Number(index)];
  if(!row)return;
  const dialog=ensureTraceDetailDialog();
  const title=$("messageTraceDetailTitle");
  const subtitle=$("messageTraceDetailSubtitle");
  const body=$("messageTraceDetailBody");
  if(title)title.textContent=`${row.conversation_date||""} · ${row.buyer||"买家"}`;
  if(subtitle)subtitle.textContent=`${row.client_name||("#"+row.client_id)} / ${row.shop_key||"-"} / ${row.seller||"-"} → ${row.buyer||"-"}`;
  if(body)body.innerHTML=`<div class="empty">正在加载当天该买家的全部 Bot 处理记录...</div>`;
  if(!dialog.open)dialog.showModal();
  const query=new URLSearchParams({
    client_id:String(row.client_id||""),
    shop_id:String(row.shop_id||row.shop_key||""),
    seller:String(row.seller||""),
    buyer:String(row.buyer||""),
    conversation_date:String(row.conversation_date||"")
  });
  try{
    const data=await api("/api/admin/message-processing-conversations/detail?"+query.toString());
    const events=(data&&data.events)||[];
    if(!body)return;
    if(!events.length){body.innerHTML=`<div class="empty">当天没有可显示的处理事件。</div>`;return;}
    body.innerHTML=`<div class="hint" style="margin-bottom:10px">共 ${esc(String(events.length))} 个处理事件，按发生时间从早到晚显示。</div><div style="max-height:65vh;overflow:auto"><table><thead><tr><th>时间（北京时间）</th><th>链路ID</th><th>阶段</th><th>状态</th><th>耗时</th><th>摘要 / 详情</th></tr></thead><tbody>${events.map(e=>`<tr><td>${esc(cnTime(e.occurred_at||e.created_at,""))}</td><td>${esc(e.trace_id||"-")}</td><td>${esc(traceStageName(e.stage))}</td><td>${badge(e.status||"-",traceStatusKind(e.status))}</td><td>${Number(e.duration_ms||0)>0?esc(e.duration_ms+"ms"):"-"}</td><td><strong>${esc(e.summary||"-")}</strong>${e.detail?`<div class="hint" style="white-space:pre-wrap;overflow-wrap:anywhere">${esc(e.detail)}</div>`:""}</td></tr>`).join("")}</tbody></table></div>`;
  }catch(err){
    if(body)body.innerHTML=`<div class="empty">加载详情失败：${esc(err&&err.message?err.message:String(err||"未知错误"))}</div>`;
  }
}

function exportMessageConversation(index){
  const row=(state.messageTraces||[])[Number(index)];
  if(!row)return;
  const query=new URLSearchParams({
    client_id:String(row.client_id||""),
    shop_id:String(row.shop_id||row.shop_key||""),
    seller:String(row.seller||""),
    buyer:String(row.buyer||""),
    conversation_date:String(row.conversation_date||"")
  });
  const anchor=document.createElement("a");
  anchor.href="/api/admin/message-processing-conversations/export?"+query.toString();
  anchor.download="";
  document.body.appendChild(anchor);
  anchor.click();
  anchor.remove();
}

function exportMessageConversations(){
  const query=new URLSearchParams();
  const windowEl=$("traceExportWindow");
  query.set("window",windowEl?String(windowEl.value||"1d"):"1d");
  [["client_id","traceClientId"],["shop_id","traceShopId"],["seller","traceSeller"],["status","traceStatus"]].forEach(([key,id])=>{
    const el=$(id);const value=el?String(el.value||"").trim():"";
    if(value)query.set(key,value);
  });
  const anchor=document.createElement("a");
  anchor.href="/api/admin/message-processing-conversations/export?"+query.toString();
  anchor.download="";
  document.body.appendChild(anchor);
  anchor.click();
  anchor.remove();
}

async function exportMessageConversationPackages(){
  const modeEl=$("traceExportMode");
  const mode=modeEl?String(modeEl.value||"time"):"time";
  const query=new URLSearchParams();
  query.set("mode",mode);
  if(mode==="count"){
    const countEl=$("traceExportCount");
    const count=countEl?Number(String(countEl.value||"").trim()):100;
    if(!Number.isInteger(count)||count<1||count>500){
      toast("导出条数必须是 1 到 500 之间的整数");
      return;
    }
    query.set("limit",String(count));
  }else{
    const windowEl=$("traceExportWindow");
    query.set("window",windowEl?String(windowEl.value||"1d"):"1d");
  }
  [["client_id","traceClientId"],["shop_id","traceShopId"],["seller","traceSeller"],["buyer","traceBuyer"],["status","traceStatus"],["trace_id","traceId"]].forEach(([key,id])=>{
    const el=$(id);const value=el?String(el.value||"").trim():"";
    if(value)query.set(key,value);
  });
  try{
    const response=await fetch("/api/admin/message-processing-conversations/export-package?"+query.toString(),{credentials:"same-origin"});
    if(!response.ok){
      let message="批量导出失败（HTTP "+response.status+"）";
      try{const payload=await response.json();if(payload&&payload.detail)message=String(payload.detail)}catch(_){}
      throw new Error(message);
    }
    const blob=await response.blob();
    if(!blob.size)throw new Error("服务端返回了空的消息记录包");
    const objectUrl=URL.createObjectURL(blob);
    const anchor=document.createElement("a");
    anchor.href=objectUrl;
    const disposition=response.headers.get("Content-Disposition")||"";
    const filenameMatch=disposition.match(/filename="?([^";]+)"?/i);
    anchor.download=filenameMatch?filenameMatch[1]:"message-processing-packages.zip";
    document.body.appendChild(anchor);
    anchor.click();
    anchor.remove();
    window.setTimeout(()=>URL.revokeObjectURL(objectUrl),30000);
    const packages=response.headers.get("X-Export-Package-Count")||"?";
    const events=response.headers.get("X-Export-Event-Count")||"?";
    toast("消息记录包已生成："+packages+" 条会话，"+events+" 个处理事件");
  }catch(err){
    toast(err&&err.message?err.message:"批量导出失败");
  }
}

function filterTrace(traceId){
  const input=$("traceId");
  if(input)input.value=traceId||"";
  loadMessageTraces().catch(err=>toast(err.message));
}

function clearTraceFilters(){
  ["traceClientId","traceShopId","traceSeller","traceBuyer","traceId"].forEach(id=>{const el=$(id);if(el)el.value=""});
  const status=$("traceStatus");if(status)status.value="";
  loadMessageTraces().catch(err=>toast(err.message));
}
