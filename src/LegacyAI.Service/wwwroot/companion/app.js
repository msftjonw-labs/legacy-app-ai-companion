'use strict';
const byId = id => document.getElementById(id);
sessionStorage.removeItem('legacyai-companion-key');
let available = false;
let applicationId = null;
let analyzing = false;
let registrationIds = [];
let showRegistrationDetails = false;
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
async function api(route,body){
  const response=await fetch('/api/'+route,{method:body===undefined?'GET':'POST',headers:body===undefined?{}:{'Content-Type':'application/json'},body:body===undefined?undefined:JSON.stringify(body)});
  const text=await response.text();
  if(!response.ok){let message=text;try{message=JSON.parse(text).error||text;}catch{}throw new Error(`HTTP ${response.status}: ${message}`);}
  return text?JSON.parse(text):null;
}
async function run(action){error('');try{await action();}catch(exception){error(exception.message);}}
function text(tag,value,parent,className){const element=document.createElement(tag);element.textContent=value;if(className)element.className=className;parent.append(element);return element;}
function button(label,parent,action){const element=text('button',label,parent);element.addEventListener('click',()=>run(action));return element;}
async function capabilities(){
  const status=await api('analysis/capabilities'),wasAvailable=available;
  applicationId=status.applicationId;available=status.ready===true;
  byId('analyze').disabled=!available||analyzing;
  if(!available)byId('progress').textContent=`Analysis unavailable: ${status.modelStatus}. The application remains independent.`;
  else if(!wasAvailable&&!analyzing)byId('progress').textContent='';
}
async function registrations(){
  const list=await api('registrations'), container=byId('registrations'), select=byId('application'), selected=select.value;
  registrationIds=list.map(registration=>registration.id);
  byId('resume').disabled=registrationIds.length===0;
  container.hidden=!showRegistrationDetails;
  container.replaceChildren();select.replaceChildren();
  for(const registration of list){
    if(registration.status==='Ready'){
      const option=document.createElement('option');option.value=registration.id;option.textContent=registration.displayName||registration.inputPath;select.append(option);
    }
    if(!showRegistrationDetails)continue;
    const card=document.createElement('article');card.className='registration';container.append(card);
    text('h3',`${registration.displayName||registration.inputPath} - ${registration.status}`,card);
    text('p',registration.message,card);
    text('p',`Source: ${registration.sourcePath||'not identified'} | Connector: ${registration.connector||'not built'} | Last successful read: ${registration.lastReadAt||'none'}`,card);
    if(registration.permission){
      const scope=registration.permission;
      text('p',`${scope.kind}: ${scope.path}\n${scope.reason}`,card,'scope');
      button(scope.requiresWindowsAccess?'Retry after Windows authorization':'Authorize this read-only scope',card,async()=>{
        await api(`registrations/${registration.id}/${scope.requiresWindowsAccess?'resume':'authorize'}`,{});await registrations();
      });
      text('p','If declined, leave registration awaiting authorization or choose an alternative source. Nothing is silently granted.',card);
    }
    if(registration.status==='NeedsInput'||registration.candidates.length>1||registration.sourcePath&&registration.status!=='Ready'){
      const executable=document.createElement('input');executable.placeholder='Select an unambiguous application executable';card.append(executable);
      button('Select application',card,async()=>{await api(`registrations/${registration.id}/application`,{path:executable.value});await registrations();});
      if(registration.candidates.length){text('p','Candidates: '+registration.candidates.join(' | '),card);}
      const source=document.createElement('input');source.placeholder='Approved database or JSON export path';source.value=registration.sourcePath||'';card.append(source);
      button('Select source',card,async()=>{await api(`registrations/${registration.id}/source`,{path:source.value});await registrations();});
    }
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
  analyzing=true;byId('analyze').disabled=true;byId('progress').textContent='Reading current authorized data and generating your answer.';
  try{
    const result=await api('analysis',{version:1,applicationId,registrationId,date:monday(today()),query});
    if(byId('query').value.trim()!==query||byId('application').value!==registrationId){
      byId('progress').textContent='The question or application changed. Submit again to receive an answer for your current selection.';
      return;
    }
    byId('summary').textContent=`Analyzed ${result.rangeStart} through ${result.rangeEnd}. Observed ${result.observedAt}; generated ${result.generatedAt}.`;
    byId('explanation').textContent=`${result.explanationStatus}: ${result.explanation||'Model explanation unavailable; rule evidence remains authoritative.'}`;
    table(byId('result'),result.alerts,[['startsAt','Time'],['severity','Severity'],['code','Finding'],['message','Summary'],['evidence','Calculated evidence']]);
    byId('progress').textContent='Analysis complete. All decisions and operational edits remain manual.';
    await registrations();
  }catch(exception){byId('progress').textContent='Analysis failed. No new answer was generated for this question.';throw exception;}
  finally{analyzing=false;await capabilities();}
}
byId('register').onclick=()=>run(async()=>{showRegistrationDetails=true;await api('registrations',{path:byId('path').value});await registrations();});
byId('refresh').onclick=()=>run(async()=>{showRegistrationDetails=true;await registrations();});
byId('resume').onclick=()=>run(async()=>{
  showRegistrationDetails=true;
  const id=byId('application').value||(registrationIds.length===1?registrationIds[0]:null);
  if(!id){await registrations();throw new Error('Select a registered application to revalidate, or resolve its pending permission/input prompts.');}
  await api(`registrations/${id}/resume`,{});await registrations();
});
byId('analyze').onclick=()=>run(analyze);
byId('query').oninput=()=>{byId('answer').hidden=true;};
byId('application').onchange=()=>{byId('answer').hidden=true;};
setInterval(async()=>{try{const wasAvailable=available;await capabilities();if(!wasAvailable&&available)await registrations();}catch(exception){available=false;byId('analyze').disabled=true;error(exception.message);byId('progress').textContent='Service unavailable. Displayed results are previous snapshots; submit again after recovery.';}},5000);
run(async()=>{await capabilities();await registrations();});
