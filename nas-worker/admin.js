"use strict";
const $=id=>document.getElementById(id);
let token="";
const msg=text=>$("message").textContent=text;
async function api(body){
  const headers={Authorization:"Bearer "+token};
  const options={headers,cache:"no-store"};
  if(body){options.method="POST";headers["Content-Type"]="application/json";options.body=JSON.stringify(body);}
  const res=await fetch("/admin/config",options);
  const data=await res.json();
  if(!res.ok)throw Error(data.error||String(res.status));
  return data;
}
async function refresh(){
  try{
    const d=await api();$("panel").hidden=false;$("refresh").disabled=false;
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
  }catch(e){msg(e.message);}
}
async function change(body){
  try{await api(body);msg("Zapisano. Worker przeładuje konfigurację po bieżącej operacji. Odśwież za chwilę.");}
  catch(e){msg(e.message);}
}
$("login").onclick=()=>{token=$("token").value.trim();$("token").value="";refresh();};
$("refresh").onclick=refresh;
$("mount").onchange=()=>{$("path").value=$("mount").value;};
$("add").onclick=()=>change({action:"add",id:$("rid").value.trim(),path:$("path").value.trim()});
$("save").onclick=()=>change({action:"intervals",reconcile_seconds:Number($("reconcile").value),backup_seconds:Number($("backup").value)});
