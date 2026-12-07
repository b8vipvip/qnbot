// Native Knowledge V2 operations. All remote mutations use the selected
// device's own V2 service and explicitly confirmed, server-claimed commands.
let v2BulkIds=new Set(),v2BulkRevision=null,v2BulkBusy=false;
function isV2Selected(id){return v2BulkIds.has(id)}
function checkV2BulkRevision(revision){
  if(v2BulkRevision!==revision){v2BulkIds.clear();v2BulkRevision=revision}
}
function renderV2BulkSelection(){
  $("knowledgeV2SelectedCount").textContent="已选 "+v2BulkIds.size+" 条";
  for(const id of ["knowledgeV2BulkDisable","knowledgeV2BulkEnable","knowledgeV2BulkDelete"])
    $(id).disabled=v2BulkBusy||!v2BulkIds.size;
}
$("knowledgeV2List").addEventListener("change",e=>{
  const id=e.target.dataset.v2SelectId;if(!id)return;
  if(e.target.checked)v2BulkIds.add(id);else v2BulkIds.delete(id);renderV2BulkSelection();
});
$("knowledgeV2SelectAll").onclick=()=>{
  for(const el of $("knowledgeV2List").querySelectorAll("[data-v2-select-id]")){v2BulkIds.add(el.dataset.v2SelectId);el.checked=true}
  renderV2BulkSelection();
};
$("knowledgeV2SelectNone").onclick=()=>{v2BulkIds.clear();renderKnowledgeV2({})};
async function v2BulkApply(action){
  if(v2BulkBusy||!v2BulkIds.size||v2BulkRevision!==state.knowledgeV2Revision)return;
  const expected=v2BulkRevision,ids=new Set(v2BulkIds),selected=state.knowledgeV2.filter(x=>ids.has(x.Id)&&x.Status!=="deleted");
  if(selected.length!==ids.size){toast("选中知识已变化，请重新选择");await loadKnowledgeV2(false);return}
  // Status is the lifecycle switch. Legacy candidate rows can be activated
  // directly; source provenance is retained and no human-approval flag is forged.
  const label={enable:"启用",disable:"停用",delete:"删除"}[action];
  if(!confirm(label+"所选 "+selected.length+" 条知识？全部修改将在同一云端版本中提交。"))return;
  v2BulkBusy=true;renderV2BulkSelection();
  try{
    await ensureKnowledgeV2Complete();
    if(state.knowledgeV2Revision!==expected)throw Object.assign(new Error("文本知识版本已变化"),{status:409});
    const now=new Date().toISOString();
    const records=state.knowledgeV2.map(x=>{
      if(!ids.has(x.Id))return x;
      if(action==="delete")return {...x,Enabled:false,Status:"deleted",UpdatedAt:now};
      const type=x.Type==="learning_candidate"?"business_fact":x.Type;
      return action==="disable"
        ? {...x,Type:type,Enabled:false,Status:"disabled",UpdatedAt:now}
        : {...x,Type:type,Enabled:true,Status:"active",UpdatedAt:now};
    });
    const r=await api("/api/bot-web/knowledge-v2?response_mode=summary",{method:"PUT",body:JSON.stringify({records,expected_revision:expected})});
    state.knowledgeV2LoadToken++;state.knowledgeV2=records;state.knowledgeV2TotalCount=records.length;state.knowledgeV2NextOffset=records.length;state.knowledgeV2HasMore=false;state.knowledgeV2Complete=true;v2BulkIds.clear();renderKnowledgeV2(r);toast(label+"完成，等待 Windows 同步");
  }catch(err){toast(err.status===409?"云端知识已变化，未应用批量操作":err.message);await loadKnowledgeV2(false)}
  finally{v2BulkBusy=false;renderV2BulkSelection()}
}
$("knowledgeV2BulkDisable").onclick=()=>v2BulkApply("disable");
$("knowledgeV2BulkEnable").onclick=()=>v2BulkApply("enable");
$("knowledgeV2BulkDelete").onclick=()=>v2BulkApply("delete");
const v2Ops={id:null,epoch:0,timer:null,busy:false,checkpoint:null,checkpointDevice:null,task:null,revisionProof:null};
const v2OpsBase="/api/bot-web/knowledge-v2/operations";
const v2OpsActive=s=>["pending","running","cancel_requested"].includes(s);
const v2OpsLabels={history_status:"读取历史断点",history_scan:"历史扫描",history_resume:"继续扫描",revision_generate:"生成修订候选",revision_list:"修订候选",revision_apply:"应用修订",revision_reject:"驳回修订",conflict_list:"事实冲突",conflict_resolve:"解决冲突",rollback_list:"可回滚修订",rollback:"回滚修订",atomic_list:"原子事实",atomic_history:"原子事实历史",atomic_revise:"单项修订",atomic_rollback:"单项回滚",atomic_conflict_preview:"原子冲突详情",atomic_conflict_batch:"批量统一原子事实"};
const v2OpsStatuses={pending:"等待设备领取",running:"执行中",cancel_requested:"等待设备取消",completed:"已完成",failed:"失败",cancelled:"已取消",abandoned:"已放弃（结果未知）"};
const v2OpsHint=t=>$("v2OpsStatus").textContent=t;
function resetV2Operations(){
  v2Ops.epoch++;clearTimeout(v2Ops.timer);v2Ops.id=null;v2Ops.task=null;v2Ops.busy=false;v2Ops.checkpoint=null;v2Ops.checkpointDevice=null;
  v2BulkIds.clear();v2BulkRevision=null;clearTimeout(state.knowledgeV2SearchTimer);state.knowledgeV2SearchTimer=null;state.knowledgeV2MoreRequestToken++;state.knowledgeV2LoadingMore=false;state.knowledgeV2LoadToken++;state.knowledgeV2=[];state.knowledgeV2Revision=0;state.knowledgeV2Feedback=null;state.knowledgeV2TotalCount=0;state.knowledgeV2NextOffset=0;state.knowledgeV2HasMore=false;state.knowledgeV2Complete=true;state.knowledgeV2Loaded=false;state.knowledgeV2Query="";state.knowledgeV2DisplayLimit=200;const search=$("knowledgeV2Search");if(search)search.value="";
  $("v2OpsResult").replaceChildren();$("v2OpsTaskList").replaceChildren();$("v2OpsDevice").replaceChildren(new Option("请选择 Windows 设备",""));
  v2OpsHint("请选择设备。");$("v2OpsFeedbackProof").textContent="等待双设备反馈同步核验";
  v2Ops.revisionProof=null;$("v2OpsRevisionProof").textContent="等待双设备修订历史核验";$("v2OpsExportProof").disabled=true;updateV2OpsControls();
}
function updateV2OpsControls(){
  const busy=v2Ops.busy||v2OpsActive(v2Ops.task?.status);
  for(const id of ["v2OpsHistoryStatus","v2OpsHistoryScan","v2OpsRevisionGenerate","v2OpsRevisionList","v2OpsConflictList","v2OpsRollbackList"])$(id).disabled=busy;
  $("v2OpsHistoryResume").disabled=busy||!v2Ops.checkpoint||v2Ops.checkpointDevice!==$("v2OpsDevice").value;
  $("v2OpsCancel").disabled=!v2Ops.task||!(v2Ops.task.status==="pending"||(["running","cancel_requested"].includes(v2Ops.task.status)&&["history_scan","history_resume","revision_generate"].includes(v2Ops.task.action)));
  $("v2OpsAbandon").disabled=!["running","cancel_requested"].includes(v2Ops.task?.status);
}
$("v2OpsDevice").onchange=()=>{v2Ops.checkpoint=null;v2Ops.checkpointDevice=null;$("v2OpsResult").replaceChildren();updateV2OpsControls()};
async function loadV2Operations(){
  const epoch=v2Ops.epoch;
  try{
    const [devices,history,revisionProof]=await Promise.all([api("/api/bot-web/knowledge-v2/devices"),api(v2OpsBase),
      api("/api/bot-web/knowledge-v2/revision-sync-status").catch(()=>null)]);
    if(epoch!==v2Ops.epoch)return;
    v2Ops.revisionProof=revisionProof;
    $("v2OpsRevisionProof").textContent=revisionProof?"修订历史云端 "+revisionProof.server_revision_count+" 条 · 最近5分钟已核验设备 "+revisionProof.verified_devices+" 台 · "+(revisionProof.two_device_nonempty_convergence?"两台设备非空修订历史一致":"尚无两台设备非空一致性证据"):"修订历史核验暂不可用";
    $("v2OpsExportProof").disabled=!revisionProof;
    const chosen=$("v2OpsDevice").value;
    const proof=$("v2OpsFeedbackProof");
    if(proof)proof.textContent="反馈事件云端 "+(devices.server_feedback_event_count??0)+" 条 · 最近90秒已核验设备 "+(devices.verified_devices??0)+" 台 · "+(devices.two_device_nonempty_convergence?"两台设备非空反馈事件集一致":"尚无两台设备非空一致性证据");
    $("v2OpsDevice").replaceChildren(new Option("请选择 Windows 设备",""),...(devices.items||[]).map(x=>new Option("设备 "+x.id.slice(0,8)+(x.online?" · 在线":" · 离线")+(x.feedback_verified?" · 反馈一致":""),x.id)));
    if((devices.items||[]).some(x=>x.id===chosen))$("v2OpsDevice").value=chosen;
    else if(devices.items?.length===1)$("v2OpsDevice").value=devices.items[0].id;
    $("v2OpsTaskList").replaceChildren(...(history.items||[]).map(x=>{
      const b=document.createElement("button");b.type="button";b.textContent="#"+x.command_id+" "+(v2OpsLabels[x.action]||x.action)+" · "+(v2OpsStatuses[x.status]||x.status);
      b.onclick=()=>pollV2Operation(x.command_id,true);return b;
    }));
    const active=(history.items||[]).find(x=>v2OpsActive(x.status));
    if(active&&!v2OpsActive(v2Ops.task?.status))pollV2Operation(active.command_id,true);
    updateV2OpsControls();
  }catch(err){if(epoch===v2Ops.epoch)v2OpsHint("设备/任务读取失败："+err.message)}
}
$("v2OpsExportProof").onclick=async()=>{
  const epoch=v2Ops.epoch;
  try{
    const proof=await api("/api/bot-web/knowledge-v2/revision-sync-status");
    if(epoch!==v2Ops.epoch)return;
    // Export only aggregate verification and opaque server-issued device references,
    // not any knowledge, shop identity, buyer message or authentication data.
    const blob=new Blob([JSON.stringify(proof,null,2)],{type:"application/json"});
    const url=URL.createObjectURL(blob),a=document.createElement("a");
    a.href=url;a.download="knowledge-v2-revision-proof-"+Date.now()+".json";a.click();
    setTimeout(()=>URL.revokeObjectURL(url),1000);
    await loadV2Operations();
  }catch(err){if(epoch===v2Ops.epoch)toast("修订凭证导出失败："+err.message)}
};
function v2OpsCard(title,lines,buttons=[]){
  const card=document.createElement("article");card.className="knowledge-card";
  const h=document.createElement("h4");h.textContent=title;card.append(h);
  for(const line of lines){const d=document.createElement("div");d.className="knowledge-answer";d.textContent=String(line??"");card.append(d)}
  for(const [label,handler] of buttons){const b=document.createElement("button");b.type="button";b.textContent=label;b.onclick=handler;card.append(b)}
  return card;
}
async function startV2Operation(action,args={},confirmed=false,device=null){
  if(v2Ops.busy||v2OpsActive(v2Ops.task?.status)){toast("已有知识操作执行中");return}
  const selected=device||$("v2OpsDevice").value;
  if(!selected){toast("请选择执行设备");return}
  const epoch=v2Ops.epoch;v2Ops.busy=true;updateV2OpsControls();
  try{
    const r=await api(v2OpsBase,{method:"POST",body:JSON.stringify({action,confirmed,device_id:selected,...args})});
    if(epoch!==v2Ops.epoch)return;
    v2Ops.task={status:"pending",action,device_id:selected};await pollV2Operation(r.command_id,true);
  }catch(err){if(epoch!==v2Ops.epoch)return;v2OpsHint("操作提交失败："+err.message);if(err.status===409&&err.detail?.command_id)await pollV2Operation(err.detail.command_id,true)}
  finally{if(epoch===v2Ops.epoch){v2Ops.busy=false;updateV2OpsControls()}}
}
function renderV2OperationResult(task){
  const data=task.result||{},list=$("v2OpsResult"),device=task.device_id,items=data.items||[];
  if(task.action==="history_status"||task.action==="history_scan"||task.action==="history_resume"){
    const cp=data.checkpoint;
    v2Ops.checkpoint=cp?.Id||data.checkpoint_id||null;v2Ops.checkpointDevice=device;v2Ops.learnKnowledge=cp?.LearnKnowledge??data.learn_knowledge??false;
    list.replaceChildren(v2OpsCard("历史扫描状态",cp?["断点："+cp.Id,"已完成联系人："+cp.Completed+"/"+cp.Total,"状态："+cp.State,"学习模式："+(cp.LearnKnowledge?"扫描并学习":"仅归档"),"有效消息："+cp.ObservedTurns,"已分析问答："+cp.AnalyzedHumanPairs,"已发布："+cp.PublishedKnowledge]:[data.coverage_warning||"本机暂无可恢复断点","归档买家消息："+(data.messages??0),"全部有效消息："+(data.observed_turns??0),"已分析问答："+(data.analyzed_pairs??0),"模型精确引用证据轮次："+(data.model_referenced_pairs??0),"补充候选："+(data.supplemented_pairs??0),"不可复用未引用："+(data.non_reusable_pairs??0),"断点已完成联系人："+(data.previously_completed_contacts??0),"发布："+(data.published??0)+" · 候选："+(data.candidates??0),"成功联系人："+(data.contacts??0)+" / "+(data.total_contacts??0),"失败："+(data.failed??0),"全量覆盖证明："+(data.coverage_verified?"已验证":"未验证")]));
  }else if(task.action==="revision_list"){
    list.replaceChildren(...items.map(x=>v2OpsCard(x.KnowledgeTitle||x.KnowledgeId,["原答案："+x.OriginalAnswer,"建议："+x.ProposedAnswer,"证据："+x.EvidenceCount+" 条 / 买家："+x.DistinctBuyerCount+" · "+x.Status],x.Status==="pending"?[
      ["应用",()=>{if(confirm("确认应用此修订？"))startV2Operation("revision_apply",{candidate_id:x.Id},true,device)}],
      ["驳回",()=>{if(confirm("确认驳回此修订？"))startV2Operation("revision_reject",{candidate_id:x.Id,reason:"Web人工驳回"},true,device)}]]:[])));
  }else if(task.action==="conflict_list"){
    list.replaceChildren(v2OpsCard("冲突检测概况",["冲突或待审查组："+(data.total_groups??items.length),data.review_incomplete?"存在未完成审查范围，不代表无冲突。":"检测预算内审查完成。",data.preview_truncated?"Web仅展示部分记录，请在Windows客户端的知识管理中查看。":"当前结果未截断。"]),...items.flatMap(x=>(x.Records||[]).map(y=>v2OpsCard(x.Subject+" / "+x.Predicate,
      [x.ResolutionMode||"同范围冲突",y.Title,y.Answer,"商品范围："+(y.ProductIds||[]).join("、"),"适用条件："+(y.Conditions||[]).join("、"),"必要上下文："+(y.RequiredContext||[]).join("、"),"排除条件："+(y.Exclusions||[]).join("、"),...(x.ReviewIncomplete?["检测预算已达上限，当前仅展示部分记录；请缩小范围继续审查。"]:x.PreviewTruncated?["本组共 "+x.TotalRecords+" 条，Web仅展示前20条；禁止从不完整预览批量停用。"]:x.RequiresScopeReview?["请编辑适用范围，不允许直接停用其他知识。"]:[])],x.RequiresScopeReview?(x.AtomicIndexKey?[["原子冲突详情",()=>startV2Operation("atomic_conflict_preview",{fact_key:x.FactKey},false,device)]]:[]):[
      ["保留此答案并停用直接冲突",()=>{if(confirm("确认解决此冲突？"))startV2Operation("conflict_resolve",{fact_key:x.FactKey,knowledge_id:y.Id,fingerprint:data.fingerprint},true,device)}],
      ["直接冲突转为候选",()=>{if(confirm("确认保留此答案并将直接冲突记录转为禁用候选？"))startV2Operation("conflict_resolve",{fact_key:x.FactKey,knowledge_id:y.Id,fingerprint:data.fingerprint,reason:"candidate"},true,device)}]]))));
  }else if(task.action==="atomic_conflict_preview"){
    const rows=data.Items||[];
    list.replaceChildren(v2OpsCard("原子冲突详情",[data.Reason||"","涉及 "+rows.length+" 项事实"]),...rows.map(x=>v2OpsCard(x.Title,[
      "事实值："+x.FactValue,"证据分句："+x.EvidenceClause,"来源："+(x.EvidenceReference||"未记录"),"父版本："+x.ParentVersion
    ],data.CanBatch?[["批量统一为此值",()=>{const count=rows.filter(y=>y.FactValue!==x.FactValue).length;if(confirm("将 "+count+" 条同范围知识的此事实统一为 "+x.FactValue+"？其他事实保留。"))startV2Operation("atomic_conflict_batch",{fact_key:data.ConflictKey,atom_id:x.AtomId,fingerprint:data.Fingerprint},true,device)}]]:[])));
  }else if(task.action==="atomic_list"||task.action==="atomic_history"){
    const id=data.knowledge_id,history=task.action==="atomic_history";
    list.replaceChildren(v2OpsCard(data.title||id,[history?"历史事实（可选择独立恢复）":"当前有效事实","共 "+(data.total??items.length)+" 条",data.truncated?"仅展示前100条，请在 Windows 查看完整记录。":""],[
      ["当前事实",()=>startV2Operation("atomic_list",{knowledge_id:id},false,device)],
      ["版本历史",()=>startV2Operation("atomic_history",{knowledge_id:id},false,device)]
    ]),...items.map(x=>v2OpsCard(x.FactValue,["原始分句："+x.EvidenceClause,"来源："+(x.SourceId||"未记录"),"证据："+(x.EvidenceReference||"未记录"),"修订："+(x.RevisionId||"未记录"),"父版本："+x.ParentVersion],history?(x.RevisionId&&data.current_parent_version?[
      ["恢复此历史事实",()=>{if(confirm("确认恢复此历史事实值？其他事实保持最新值。"))startV2Operation("atomic_rollback",{knowledge_id:id,revision_id:x.RevisionId,atom_id:x.Id,fingerprint:data.current_parent_version},true,device)}]
    ]:[]):[
      ["单项修订",()=>{const value=prompt("输入新的同单位事实值（例如30元，状态已/未，支持1/不支持-1）",x.FactValue);if(value!==null&&value.trim()&&confirm("确认修订这一项事实？"))startV2Operation("atomic_revise",{knowledge_id:id,atom_id:x.Id,fingerprint:x.ParentVersion,replacement_value:value.trim()},true,device)}],
      ["回滚最近修订",()=>{if(confirm("确认尝试独立回滚这一项事实？"))startV2Operation("atomic_rollback",{knowledge_id:id,atom_id:x.Id,fingerprint:x.ParentVersion},true,device)}]
    ])));
  }else if(task.action==="rollback_list"){
    list.replaceChildren(...items.map(x=>v2OpsCard(x.title,["当前："+x.current_answer,"回滚为："+x.previous_answer],[
      ["回滚此修订",()=>{if(confirm("确认回滚此修订？"))startV2Operation("rollback",{knowledge_id:x.knowledge_id,revision_id:x.revision_id,fingerprint:x.fingerprint},true,device)}]])));
  }else{
    list.replaceChildren(v2OpsCard("操作结果",Object.entries(data).map(([k,v])=>k+"："+String(v))));
    if(["revision_apply","conflict_resolve","rollback","atomic_revise","atomic_rollback","atomic_conflict_batch"].includes(task.action))loadKnowledgeV2(false);
    if(data.knowledge_id&&["atomic_revise","atomic_rollback"].includes(task.action))
      list.append(v2OpsCard("继续管理",[],[["刷新当前原子事实",()=>startV2Operation("atomic_list",{knowledge_id:data.knowledge_id},false,device)]]));
  }
  if(!list.childNodes.length)list.append(v2OpsCard("暂无记录",[]));
}
async function pollV2Operation(id,select=false){
  if(select){clearTimeout(v2Ops.timer);v2Ops.id=id}
  const epoch=v2Ops.epoch;
  try{
    const task=await api(v2OpsBase+"/"+Number(id));
    if(epoch!==v2Ops.epoch||v2Ops.id!==id)return;
    v2Ops.task=task;const p=task.result||{};
    v2OpsHint("#"+id+" "+(v2OpsLabels[task.action]||task.action)+" · "+(v2OpsStatuses[task.status]||task.status)+(p.phase?" · "+p.phase+" · 联系人 "+(p.contacts??0)+"/"+(p.total_contacts??0)+" · 消息 "+(p.messages??0):"")+(task.error?" · "+task.error:""));
    if(v2OpsActive(task.status))v2Ops.timer=setTimeout(()=>pollV2Operation(id),2500);
    else if(task.status==="completed")renderV2OperationResult(task);
    updateV2OpsControls();
  }catch(err){if(epoch===v2Ops.epoch&&v2Ops.id===id){v2OpsHint("任务查询失败："+err.message);v2Ops.timer=setTimeout(()=>pollV2Operation(id),5000)}}
}
$("v2OpsRefresh").onclick=loadV2Operations;
$("v2OpsHistoryStatus").onclick=()=>startV2Operation("history_status",{learn_knowledge:$("v2OpsLearnKnowledge").checked});
$("v2OpsHistoryScan").onclick=()=>{const n=Number($("v2OpsMaxContacts").value);if(!Number.isInteger(n)||n<1||n>5000){toast("联系人上限须为1至5000");return}if(confirm("开始扫描所选设备的千牛历史消息？扫描会切换聊天窗口。"))startV2Operation("history_scan",{max_contacts:n,learn_knowledge:$("v2OpsLearnKnowledge").checked},true)};
$("v2OpsHistoryResume").onclick=()=>{if(v2Ops.checkpoint&&v2Ops.checkpointDevice===$("v2OpsDevice").value&&confirm("继续原设备的历史扫描断点？"))startV2Operation("history_resume",{checkpoint_id:v2Ops.checkpoint,learn_knowledge:v2Ops.learnKnowledge},true,v2Ops.checkpointDevice)};
$("v2OpsRevisionGenerate").onclick=()=>{if(confirm("基于真实人工反馈生成修订候选？"))startV2Operation("revision_generate",{},true)};
$("v2OpsRevisionList").onclick=()=>startV2Operation("revision_list");
$("v2OpsConflictList").onclick=()=>startV2Operation("conflict_list");
$("v2OpsRollbackList").onclick=()=>startV2Operation("rollback_list");
async function changeV2Task(action){
  if(!v2Ops.id||!confirm(action==="abandon"?"确认放弃失联任务？原任务执行结果可能未知，请先查看设备和知识状态。":"确认取消当前任务？"))return;
  try{await api(v2OpsBase+"/"+v2Ops.id+"/"+action,{method:"POST"});await pollV2Operation(v2Ops.id,true)}catch(err){toast(err.message)}
}
$("v2OpsCancel").onclick=()=>changeV2Task("cancel");
$("v2OpsAbandon").onclick=()=>changeV2Task("abandon");
renderV2BulkSelection();updateV2OpsControls();

// Web Knowledge Center: multi-turn, read-only Windows reception simulator.
let receptionTestHistory=[];
let receptionTestFirstInquiryUsed=false;
let receptionTestOrderDedupKeys=[];
let receptionTestPendingCard=null;
function showKnowledgeCenterView(view){
  const manage=view!=="test";
  const manageView=$("knowledgeManageView"),testView=$("knowledgeReceptionView");
  const manageTab=$("knowledgeManageViewTab"),testTab=$("knowledgeReceptionViewTab");
  if(manageView)manageView.hidden=!manage;
  if(testView)testView.hidden=manage;
  if(manageTab){manageTab.classList.toggle("active",manage);manageTab.setAttribute("aria-selected",String(manage))}
  if(testTab){testTab.classList.toggle("active",!manage);testTab.setAttribute("aria-selected",String(!manage))}
  if(!manage)loadReceptionTestDevices();
}
function showKnowledgeManagementTab(tab){
  const text=tab!=="image";
  const textView=$("knowledgeTextWorkspace"),imageView=$("knowledgeImageWorkspace");
  const textTab=$("knowledgeTextTab"),imageTab=$("knowledgeImageTab");
  if(textView)textView.hidden=!text;
  if(imageView)imageView.hidden=text;
  if(textTab){textTab.classList.toggle("active",text);textTab.setAttribute("aria-selected",String(text))}
  if(imageTab){imageTab.classList.toggle("active",!text);imageTab.setAttribute("aria-selected",String(!text))}
}
async function loadReceptionTestDevices(){
  const select=$("receptionTestDevice");
  if(!select)return;
  const previous=select.value;
  select.replaceChildren(new Option("正在读取在线设备…",""));
  try{
    const response=await api("/api/bot-web/knowledge-v2/devices");
    const online=(response.items||[]).filter(x=>x.online);
    select.replaceChildren(new Option(online.length?"请选择在线 Windows 设备":"暂无在线 Windows 设备",""),
      ...online.map(x=>new Option("设备 "+String(x.id||"").slice(0,8)+" · 在线"+(x.feedback_verified?" · 同步已核验":""),x.id)));
    if(online.some(x=>x.id===previous))select.value=previous;
    else if(online.length===1)select.value=online[0].id;
    $("receptionTestStatus").textContent=online.length?"已发现 "+online.length+" 台在线 Windows 设备。":"当前没有在线 Windows 设备，请先启动并连接 Windows 客户端。";
  }catch(err){
    select.replaceChildren(new Option("设备列表读取失败",""));
    $("receptionTestStatus").textContent="读取设备失败："+err.message;
  }
  updateV2OpsControls();
}
function updateReceptionTestEventMode(){
  const eventScene=$("receptionTestEvent")?.value||"";
  const run=$("receptionTestRunBtn");
  if(run)run.textContent=eventScene?"触发模拟事件":"发送模拟消息";
}
function renderReceptionTestResult(data){
  const target=$("receptionTestResult");
  if(!target)return;
  if(target.querySelector(".empty"))target.replaceChildren();
  if(receptionTestPendingCard&&receptionTestPendingCard.parentNode)receptionTestPendingCard.parentNode.removeChild(receptionTestPendingCard);
  receptionTestPendingCard=null;
  const isEvent=data.is_event===true;
  const question=data.question||"";
  const reply=data.reply||"模拟流程未返回回复文本。";
  const eventLines=["订单号："+(data.order_id||"未设置"),"金额："+(data.amount||"未设置"),"商品："+(data.product||"未设置")];
  const userCard=v2OpsCard(isEvent?"模拟事件 · "+(data.event_scene||"事件"):"模拟买家",isEvent?eventLines:[question]);
  const botCard=v2OpsCard("Bot · "+(data.source||"沙盒"),[reply]);
  const diagnostics=[
    "结果："+(data.outcome||"已完成"),
    "Knowledge V2 未直答："+(data.is_knowledge_miss?"是":"否"),
    "高风险判断："+(data.is_high_risk?"是":"否")+" · 冲突："+(data.has_conflict?"是":"否"),
    "AI 回退："+(data.ai_attempted?"已调用（可能消耗额度）":(isEvent?"订单事件不调用AI":"未调用")),
    "历史上下文："+(data.history_count??0)+" 条",
    "候选知识："+(data.knowledge_candidates||"无")
  ];
  if(data.detail)diagnostics.push("详细诊断："+data.detail);
  target.append(userCard,botCard,v2OpsCard("接待诊断",diagnostics));
  receptionTestFirstInquiryUsed=data.first_inquiry_used===true;
  if(isEvent&&data.order_dedup_key&&!receptionTestOrderDedupKeys.includes(data.order_dedup_key)){
    receptionTestOrderDedupKeys.push(data.order_dedup_key);
    if(receptionTestOrderDedupKeys.length>50)receptionTestOrderDedupKeys=receptionTestOrderDedupKeys.slice(-50);
  }
  if(!isEvent){
    receptionTestHistory.push({role:"user",content:question});
    const assistantContext=data.suggested_answer||reply;
    if(assistantContext)receptionTestHistory.push({role:"assistant",content:assistantContext});
    if(receptionTestHistory.length>12)receptionTestHistory=receptionTestHistory.slice(-12);
    $("receptionTestQuestion").value="";
  }
  target.scrollTop=target.scrollHeight;
}
const renderV2OperationResultBeforeReceptionTest=renderV2OperationResult;
renderV2OperationResult=function(task){
  if(task.action==="reception_test"){
    const envelope=task.result||{};
    renderReceptionTestResult(envelope.result||{});
    return;
  }
  return renderV2OperationResultBeforeReceptionTest(task);
};
const pollV2OperationBeforeReceptionTest=pollV2Operation;
pollV2Operation=async function(id,select=false){
  await pollV2OperationBeforeReceptionTest(id,select);
  const task=v2Ops.task;
  if(!task||task.action!=="reception_test")return;
  if(v2OpsActive(task.status))$("receptionTestStatus").textContent="模拟接待流程执行中，正在等待 Windows Bot 返回结果…";
  else if(task.status==="completed"&&task.result?.success!==false)$("receptionTestStatus").textContent="本轮模拟完成。可继续追问，或点击“新会话”重新开始。";
  else{
    $("receptionTestStatus").textContent="模拟测试失败："+(task.error||task.result?.error||"Windows Bot 未返回成功结果");
    if(receptionTestPendingCard&&receptionTestPendingCard.parentNode)receptionTestPendingCard.parentNode.removeChild(receptionTestPendingCard);
    receptionTestPendingCard=null;
    $("receptionTestResult").append(v2OpsCard("模拟失败",[$("receptionTestStatus").textContent]));
  }
};
const updateV2OpsControlsBeforeReceptionTest=updateV2OpsControls;
updateV2OpsControls=function(){
  updateV2OpsControlsBeforeReceptionTest();
  const busy=v2Ops.busy||v2OpsActive(v2Ops.task?.status);
  const run=$("receptionTestRunBtn"),device=$("receptionTestDevice");
  if(run)run.disabled=busy||!device||!device.value;
  const newSession=$("receptionTestNewSession"),question=$("receptionTestQuestion"),ai=$("receptionTestEnableAi");
  const eventSelect=$("receptionTestEvent");
  if(newSession)newSession.disabled=busy;
  if(question)question.disabled=busy;
  if(ai)ai.disabled=busy||!!(eventSelect&&eventSelect.value);
  if(eventSelect)eventSelect.disabled=busy;
  ["receptionTestOrderId","receptionTestAmount","receptionTestProduct"].forEach(id=>{const field=$(id);if(field)field.disabled=busy});
  updateReceptionTestEventMode();
};
const startV2OperationBeforeReceptionTest=startV2Operation;
startV2Operation=async function(action,args={},confirmed=false,device=null){
  if(action==="reception_test"){
    const isEvent=!!args.event_scene;
    $("receptionTestStatus").textContent=isEvent?"正在提交模拟订单事件…":"正在提交模拟接待消息…";
    const resultList=$("receptionTestResult");
    if(resultList.querySelector(".empty"))resultList.replaceChildren();
    receptionTestPendingCard=v2OpsCard(isEvent?"模拟事件处理中":"模拟消息处理中",["正在等待所选 Windows 客户端执行模拟规则与 AI 回退。"]);
    $("receptionTestResult").append(receptionTestPendingCard);
  }
  const previousId=v2Ops.id;
  await startV2OperationBeforeReceptionTest(action,args,confirmed,device);
  if(action==="reception_test"&&v2Ops.id===previousId&&!v2OpsActive(v2Ops.task?.status)){
    const hint=$("v2OpsStatus")?.textContent||"";
    if(hint.includes("失败")){
      $("receptionTestStatus").textContent=hint;
      if(receptionTestPendingCard&&receptionTestPendingCard.parentNode)receptionTestPendingCard.parentNode.removeChild(receptionTestPendingCard);
      receptionTestPendingCard=null;
    }
  }
};
function resetReceptionTestSession(){
  receptionTestHistory=[];
  receptionTestFirstInquiryUsed=false;
  receptionTestOrderDedupKeys=[];
  receptionTestPendingCard=null;
  $("receptionTestQuestion").value="";
  $("receptionTestEvent").value="";
  $("receptionTestResult").replaceChildren(v2OpsCard("新会话已开始",["输入第一条模拟买家消息即可开始。"]));
  $("receptionTestStatus").textContent="模拟会话已重置；不会影响真实买家会话。";
  updateReceptionTestEventMode();
}
$("knowledgeManageViewTab").onclick=()=>showKnowledgeCenterView("manage");
$("knowledgeReceptionViewTab").onclick=()=>showKnowledgeCenterView("test");
$("knowledgeTextTab").onclick=()=>showKnowledgeManagementTab("text");
$("knowledgeImageTab").onclick=()=>showKnowledgeManagementTab("image");
$("refreshReceptionTestDevices").onclick=loadReceptionTestDevices;
$("receptionTestDevice").onchange=updateV2OpsControls;
$("receptionTestNewSession").onclick=resetReceptionTestSession;
$("receptionTestEvent").onchange=()=>{updateReceptionTestEventMode();updateV2OpsControls()};
$("receptionTestRunBtn").onclick=()=>{
  const question=$("receptionTestQuestion").value.trim();
  const device=$("receptionTestDevice").value;
  const eventScene=$("receptionTestEvent").value;
  if(!eventScene&&!question){toast("请输入一个买家问题，或选择模拟订单事件");return}
  if(!device){toast("请选择在线 Windows 设备");return}
  const history=receptionTestHistory.slice(-12);
  const useAi=!eventScene&&$("receptionTestEnableAi").checked;
  const order_id=$("receptionTestOrderId").value.trim();
  const amount=$("receptionTestAmount").value.trim();
  const product=$("receptionTestProduct").value.trim();
  startV2Operation("reception_test",{question,event_scene:eventScene,order_id,amount,product,history,use_ai:useAi,first_inquiry_used:receptionTestFirstInquiryUsed,order_dedup_keys:receptionTestOrderDedupKeys},false,device);
};
showKnowledgeCenterView("manage");
showKnowledgeManagementTab("text");
updateV2OpsControls();
