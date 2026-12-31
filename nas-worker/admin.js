"use strict";
const $=id=>document.getElementById(id);

const msg=text=>$("message").textContent=text;
async function api(body,path="/admin/config",credential=""){
  const headers={};
  if(credential)headers.Authorization="Bearer "+credential;
  const options={headers,cache:"no-store",credentials:"same-origin"};
  if(body){options.method="POST";headers["Content-Type"]="application/json";options.body=JSON.stringify(body);}
  const res=await fetch(path,options);
  const data=await res.json();
  if(!res.ok){const error=Error(data.error||String(res.status));error.status=res.status;throw error;}
  return data;
}
async function refresh(){
  try{
    const d=await api();$("panel").hidden=false;$("refresh").disabled=false;$("logout").hidden=false;$("loginForm").hidden=true;
    const rows=$("sources");rows.replaceChildren();
    for(const root of d.config.roots){
      const state=d.status.roots.find(x=>x.id===root.id)||{};
      const tr=document.createElement("tr");
      for(const value of [root.id+" · "+root.path,state.count??"—",root.enabled===false?"Wyłączone":state.complete?"Gotowe":state.error||"Oczekiwanie"]){
        const td=document.createElement("td");td.textContent=value;tr.append(td);
      }
      const td=document.createElement("td"),btn=document.createElement("button");
      btn.textContent=root.enabled===false?"Włącz":"Wyłącz";btn.disabled=d.reloading;
      btn.onclick=()=>change({action:"toggle",id:root.id,enabled:root.enabled===false});
      td.append(btn);tr.append(td);rows.append(tr);
    }
    const sel=$("mount");sel.replaceChildren();
    for(const mount of d.mounts){const o=document.createElement("option");o.value=mount.path;o.textContent=mount.label+" — "+mount.path;sel.append(o);}
    if(!$("path").value)$("path").value=sel.value;
    $("reconcile").value=d.config.reconcile_seconds??1800;$("backup").value=d.config.backup_seconds??86400;
    msg(d.reloading?"Zapisano; worker przeładuje konfigurację po bieżącej operacji.":"Połączono.");
  }catch(e){if(e.status===401){signedOut();msg("Zaloguj się tokenem administratora.");}else msg(e.message);}
}
async function change(body){
  try{await api(body);msg("Zapisano. Worker przeładuje konfigurację po bieżącej operacji. Odśwież za chwilę.");}
  catch(e){msg(e.message);}
}
function signedOut(){
  $("panel").hidden=true;$("refresh").disabled=true;
  $("logout").hidden=true;$("loginForm").hidden=false;$("apiKey").value="";
  $("apiKey").type="password";$("showKey").textContent="Pokaż";$("copyKey").disabled=true;
}
$("loginForm").onsubmit=async e=>{
  e.preventDefault();
  $("login").disabled=true;
  try {
    await api({remember:$("remember").checked},"/admin/login",$("token").value.trim());
    $("token").value="";
    await refresh();
  } catch(e){msg(e.status===401?"Nieprawidłowy token administratora.":e.message);}
  finally{$("login").disabled=false;}
};
$("logout").onclick=async()=>{
  try{await api({},"/admin/logout");signedOut();msg("Wylogowano.");}
  catch(e){msg(e.message);}
};
$("showKey").onclick=async()=>{
  try{
    if($("apiKey").type==="text"){
      $("apiKey").type="password";$("apiKey").value="";$("showKey").textContent="Pokaż";$("copyKey").disabled=true;return;
    }
    const data=await api(null,"/admin/keys");
    if(!data.api_token)throw Error("Brak skonfigurowanego tokenu API.");
    $("apiKey").value=data.api_token;$("apiKey").type="text";$("showKey").textContent="Ukryj";$("copyKey").disabled=false;
  }catch(e){msg(e.message);}
};
$("copyKey").onclick=async()=>{
  try{await navigator.clipboard.writeText($("apiKey").value);msg("Skopiowano token API.");}
  catch(e){$("apiKey").select();msg("Skopiuj zaznaczony token ręcznie.");}
};
$("refresh").onclick=refresh;
$("mount").onchange=()=>{$("path").value=$("mount").value;};
$("add").onclick=()=>change({action:"add",id:$("rid").value.trim(),path:$("path").value.trim()});
$("save").onclick=()=>change({action:"intervals",reconcile_seconds:Number($("reconcile").value),backup_seconds:Number($("backup").value)});

refresh(); // Restore remembered signed session automatically.
