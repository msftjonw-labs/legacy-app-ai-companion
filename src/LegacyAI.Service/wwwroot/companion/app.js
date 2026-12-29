'use strict';
const byId = id => document.getElementById(id);
sessionStorage.removeItem('legacyai-companion-key');
let available = false;
let applicationId = null;
let analyzing = false;
let registrationIds = [];
let registrationList = [];
let showRegistrationDetails = false;
let showRegistrationLogs = false;
let registering = false;
let popupRegistrationId = null;
function today(){
  const dates=new Intl.DateTimeFormat('en-CA',{timeZone:'America/Los_Angeles',year:'numeric',month:'2-digit',day:'2-digit'}).formatToParts(new Date());
  const part=name=>dates.find(p=>p.type===name).value;
  return `${part('year')}-${part('month')}-${part('day')}`;
}
const day = value => new Date(value + 'T12:00:00Z');
const iso = value => value.toISOString().slice(0,10);
const plus = (value,count) => { const date = day(value); date.setUTCDate(date.getUTCDate()+count); return iso(date); };
const monday = value => plus(value,-((day(value).getUTCDay()+6)%7));
byId('analyze').disabled=true;
function error(message){byId('error').textContent=message;}
async function api(route,body,method){
  const response=await fetch('/api/'+route,{method:method||(body===undefined?'GET':'POST'),headers:body===undefined?{}:{'Content-Type':'application/json'},body:body===undefined?undefined:JSON.stringify(body)});
  const text=await response.text();
  if(!response.ok){let message=text;try{message=JSON.parse(text).error||text;}catch{}throw new Error(`HTTP ${response.status}: ${message}`);}
  return text?JSON.parse(text):null;
}
async function run(action,errorId='error'){error('');byId(errorId).textContent='';try{await action();}catch(exception){error(exception.message);byId(errorId).textContent=exception.message;}}
async function registrationAction(action){
  if(registering)return;
  registering=true;
  for(const element of document.querySelectorAll('#register, #refresh, #remove, #remove-target, #remove-confirm, #approval-authorize, #approval-resolve, #logs, #approval-scopes button, #registrations button, #registration-logs button'))element.disabled=true;
  byId('registration-progress').textContent='Updating registration in the background...';
  try{
    await action();
    byId('registration-progress').textContent='Registration status updated. Review any requested access in the approval popup to continue.';
  }catch(exception){
    byId('registration-progress').textContent='Registration did not complete. Review the error and Logs, then retry.';
    throw exception;
  }finally{
    registering=false;
    for(const element of document.querySelectorAll('#register, #refresh, #remove-target, #remove-confirm, #logs, #approval-scopes button, #registrations button, #registration-logs button'))element.disabled=false;
    popupActions();
    byId('remove').disabled=analyzing||registrationIds.length===0;
  }
}
function text(tag,value,parent,className){const element=document.createElement(tag);element.textContent=value;if(className)element.className=className;parent.append(element);return element;}
function button(label,parent,action,errorId='error'){const element=text('button',label,parent);element.addEventListener('click',()=>run(action,errorId));return element;}
function popupActions(){
  const registration=registrationList.find(item=>item.id===popupRegistrationId);
  byId('approval-authorize').disabled=registering||!registration?.permission;
  byId('approval-authorize').title=registration?.permission?.requiresWindowsAccess
    ?'Retry validation after the application owner arranges Windows access. This does not change Windows permissions.'
    :'Approve only the displayed read scopes for this application. No external repairs are performed.';
  byId('approval-resolve').disabled=registering||!registration;
  byId('logs').disabled=registering||!registration;
}
async function capabilities(){
  const status=await api('analysis/capabilities'),wasAvailable=available;
  applicationId=status.applicationId;available=status.ready===true;
  byId('analyze').disabled=!available||analyzing;
  byId('remove').disabled=registering||analyzing||registrationIds.length===0;
  if(!available)byId('progress').textContent=`Analysis unavailable: ${status.modelStatus}. The application remains independent.`;
  else if(!wasAvailable&&!analyzing)byId('progress').textContent='';
}
async function registrations(){
  const list=await api('registrations'), container=byId('registrations'), select=byId('application'), selected=select.value;
  registrationList=list;
  registrationIds=list.map(registration=>registration.id);
  if(!registrationIds.includes(popupRegistrationId))popupRegistrationId=null;
  popupActions();
  byId('remove').disabled=registering||analyzing||registrationIds.length===0;
  container.hidden=!showRegistrationDetails;
  container.replaceChildren();select.replaceChildren();
  const logs=byId('registration-logs');
  logs.hidden=!showRegistrationLogs;logs.replaceChildren();
  if(showRegistrationLogs)text('h3','Registration logs',logs);
  for(const registration of list){
    if(registration.status==='Ready'){
      const option=document.createElement('option');option.value=registration.id;option.textContent=registration.displayName||registration.inputPath;select.append(option);
    }
    if(showRegistrationLogs&&registration.id===popupRegistrationId){
      const details=document.createElement('article');details.className='registration';logs.append(details);
      text('h4',registration.displayName||registration.inputPath,details);
      text('p',registration.message,details);
      text('p',`Source: ${registration.sourcePath||'not identified'} | Connector: ${registration.connector||'not built'} | Last successful read: ${registration.lastReadAt||'none'}`,details);
      const history=document.createElement('div');details.append(history);
      table(history,registration.logs||[],[['timestamp','Time'],['operation','Operation'],['message','Details']]);
      if(registration.status==='NeedsInput'&&registration.executable){
        if(registration.candidates.length)text('p','Source candidates: '+registration.candidates.join(' | '),details);
        const source=document.createElement('input');source.placeholder='Database or JSON export path';source.value=registration.sourcePath||'';source.setAttribute('aria-label','Alternative data source path');details.append(source);
        button('Use alternative source',details,()=>registrationAction(async()=>{
          popupRegistrationId=registration.id;
          await api(`registrations/${registration.id}/source`,{path:source.value});await registrations();
        }),'approval-error').disabled=registering;
      }
    }
    if(showRegistrationDetails&&registration.status!=='Ready'){
      const card=document.createElement('article');card.className='registration';container.append(card);
      text('h3',`${registration.displayName||registration.inputPath} - ${registration.status}`,card);
      text('p',registration.status==='Ready'?'Ready to answer questions.':registration.status==='AwaitingAuthorization'
        ?'Read-only access approval is required.':'Registration needs attention. Open Logs for details and recovery options.',card);
      button('Open registration',card,async()=>{
        popupRegistrationId=registration.id;showRegistrationLogs=false;byId('logs').setAttribute('aria-expanded','false');await registrations();
        byId('approval-error').textContent='';byId('approval-dialog').showModal();
      }).disabled=registering;
    }
  }
  if(showRegistrationLogs&&list.length===0)text('p','No registration operations yet.',logs);
  const dialog=byId('approval-dialog'),approvals=byId('approval-scopes');
  approvals.replaceChildren();
  if(popupRegistrationId){
    for(const registration of list.filter(item=>item.id===popupRegistrationId)){
      const scope=registration.permission,card=document.createElement('article');card.className='registration';approvals.append(card);
      text('h4',`${registration.displayName||registration.inputPath} - ${registration.status}`,card);
      text('p',registration.message,card);
      if(registration.resolution){
        text('h5','Last Resolve result',card);
        text('p',registration.resolution.summary,card);
        const actions=document.createElement('div');card.append(actions);
        table(actions,registration.resolution.actions.map(action=>({
          target:action.target,operation:action.operation,
          status:action.executed?'Completed (Companion only)':action.requiresAuthorization?'Requires approval or manual owner action':'Requires your selection; not executed'
        })),[['target','File / scope'],['operation','Required operation'],['status','Status']]);
        text('p','External repairs are manual steps only. Authorize grants listed read scopes, not permission to edit files or database settings.',card);
      }
      if(registration.sqlServer){
        const sql=registration.sqlServer;
        text('p',`SQL Server: ${sql.server}\nDatabase: ${sql.database}\nAuthentication: ${sql.integratedSecurity?'Host bridge Windows identity':'Locally configured SQL login'}`,card,'scope');
      }
      if(registration.discoveryFiles?.length){
        text('p','Metadata/configuration files read under the discovery permission granted by Start:',card);
        for(const file of registration.discoveryFiles)text('p',file,card);
      }
      if(scope){
        text('p','Exact scopes and operations requiring authorization:',card);
        const scopes=registration.requestedScopes?.length?registration.requestedScopes:[scope];
        for(const requested of scopes)text('p',`${requested.kind}: ${requested.path}\n${requested.reason}`,card,'scope');
        text('p','You can leave this pending without granting access.',card);
        if(scope.requiresWindowsAccess)text('p','Arrange Windows access manually, then click Authorize to retry validation. This button does not change Windows permissions.',card);
      }else if(registration.status==='NeedsInput'){
        text('p','Open Logs for source selection and manual recovery. Resolve does not modify the application or its data.',card);
      }
    }
  }else if(dialog.open){
    dialog.close();
  }
  if([...select.options].some(o=>o.value===selected))select.value=selected;
}
function table(target,rows,columns){
  target.replaceChildren();const element=document.createElement('table'),head=document.createElement('tr');
  for(const [,label] of columns)text('th',label,head);element.append(head);
  for(const row of rows){const line=document.createElement('tr');if(row.severity)line.className=row.severity;
    for(const [field]of columns)text('td',row[field]===null||row[field]===undefined?'Not observed':String(row[field]),line);element.append(line);}
  target.append(element);
}
async function analyze(){
  if(analyzing)return;
  if(!byId('application').value)throw new Error('Complete application registration and permissions first.');
  const query=byId('query').value.trim();
  if(!query)throw new Error('Ask your question before submitting.');
  if(!available||!applicationId)throw new Error('Analysis is unavailable. Retry when the local service is ready.');
  const registrationId=byId('application').value;
  byId('answer').hidden=false;
  for(const id of ['summary','explanation','result'])byId(id).replaceChildren();
  analyzing=true;byId('analyze').disabled=true;byId('remove').disabled=true;byId('progress').textContent='Reviewing authorized schema, validating an analysis plan, and calculating your answer.';
  try{
    const result=await api('analysis',{version:1,applicationId,registrationId,query});
    if(byId('query').value.trim()!==query||byId('application').value!==registrationId){
      byId('progress').textContent='The question or application changed. Submit again to receive an answer for your current selection.';
      return;
    }
    byId('summary').textContent=result.status==='clarification_required'?'Clarification needed before calculating an answer.':
      `Analyzed ${result.plan.collection}: ${result.matchingRows} matching rows of ${result.sourceRows}. Observed ${result.observedAt}; generated ${result.generatedAt}.${result.displayTruncated?' Display is limited; calculations use all matching rows.':''}`;
    byId('explanation').textContent=result.clarification||result.evidence;
    const columns=result.plan.measures.length?[...result.plan.groupBy,...result.plan.measures.map(measure=>measure.name)]:result.plan.columns;
    table(byId('result'),result.rows,columns.map(column=>[column,column]));
    if(result.status==='completed')text('pre',JSON.stringify(result.plan,null,2),byId('explanation'));
    byId('progress').textContent=result.status==='clarification_required'?'Clarify the meaning in your question and submit again.':
      'Analysis complete. Results are calculated from the displayed plan; all operational edits remain manual.';
    await registrations();
  }catch(exception){byId('progress').textContent='Analysis failed. No new answer was generated for this question.';throw exception;}
  finally{analyzing=false;await capabilities();}
}
byId('register').onclick=()=>run(()=>registrationAction(async()=>{
  const path=byId('path').value.trim();
  if(!/\.exe$/i.test(path))throw new Error('Enter the application executable path (.exe).');
  showRegistrationDetails=true;const registration=await api('registrations',{path,discover:true});popupRegistrationId=registration.id;
  showRegistrationLogs=false;byId('logs').setAttribute('aria-expanded','false');await registrations();
  byId('approval-error').textContent='';if(!byId('approval-dialog').open)byId('approval-dialog').showModal();
}));
byId('refresh').onclick=()=>run(()=>registrationAction(async()=>{showRegistrationDetails=true;await registrations();}));
byId('approval-close').onclick=()=>byId('approval-dialog').close();
byId('approval-resolve').onclick=()=>run(()=>registrationAction(async()=>{
  if(!registrationIds.includes(popupRegistrationId))throw new Error('Select the application registration to resolve.');
  await api(`registrations/${popupRegistrationId}/resolve`,{});await registrations();
}),'approval-error');
byId('approval-authorize').onclick=()=>run(()=>registrationAction(async()=>{
  const registration=registrationList.find(item=>item.id===popupRegistrationId);
  if(!registration?.permission)throw new Error('No permission is pending for the selected application.');
  await api(`registrations/${registration.id}/${registration.permission.requiresWindowsAccess?'resume':'authorize'}`,{});await registrations();
}),'approval-error');
byId('remove').onclick=()=>run(async()=>{
  if(registering||analyzing)throw new Error('Wait for the current operation to finish before removing a registration.');
  await registrations();
  if(registrationList.length===0)throw new Error('There are no application registrations to remove.');
  const target=byId('remove-target');
  target.replaceChildren();
  const all=document.createElement('option');all.value='all';all.textContent='All';target.append(all);
  for(const registration of registrationList){
    const option=document.createElement('option');option.value=registration.id;
    option.textContent=`${registration.displayName?registration.displayName+' - ':''}${registration.inputPath} (${registration.status})`;target.append(option);
  }
  target.selectedIndex=-1;
  if(byId('application').value)target.value=byId('application').value;
  byId('remove-error').textContent='';
  byId('remove-dialog').showModal();
});
byId('remove-cancel').onclick=()=>byId('remove-dialog').close();
byId('remove-form').onsubmit=event=>{
  event.preventDefault();
  if(registering)return;
  return run(async()=>{
    if(analyzing)throw new Error('Wait for the current analysis to finish before removing a registration.');
    const id=byId('remove-target').value;
    if(id!=='all'&&!registrationIds.includes(id))throw new Error('Select the application registration to remove, or All.');
    await registrationAction(async()=>{
      await api(id==='all'?'registrations':`registrations/${id}`,undefined,'DELETE');
      byId('remove-dialog').close();byId('answer').hidden=true;
      for(const name of ['summary','explanation','result'])byId(name).replaceChildren();
      byId('progress').textContent='';
      showRegistrationDetails=true;await registrations();
    });
    byId('registration-progress').textContent=id==='all'?'All application registrations removed.':'Application registration removed.';
  },'remove-error');
};
byId('logs').onclick=()=>run(async()=>{
  if(registering)return;
  showRegistrationLogs=!showRegistrationLogs;byId('logs').setAttribute('aria-expanded',String(showRegistrationLogs));await registrations();
},'approval-error');
byId('analyze').onclick=()=>run(analyze);
byId('query').oninput=()=>{byId('answer').hidden=true;};
byId('application').onchange=()=>{byId('answer').hidden=true;};
setInterval(async()=>{try{const wasAvailable=available;await capabilities();if(!wasAvailable&&available)await registrations();}catch(exception){available=false;byId('analyze').disabled=true;error(exception.message);byId('progress').textContent='Service unavailable. Displayed results are previous snapshots; submit again after recovery.';}},5000);
run(async()=>{await capabilities();await registrations();});
