'use strict';
// The running assembly is authoritative; do not duplicate the release version in HTML.
fetch('/healthz',{cache:'no-store'}).then(r=>{if(!r.ok)throw new Error('version unavailable');return r.json();}).then(info=>{
 if(typeof info.version==='string'&&/^\d+\.\d+\.\d+(?:-[a-zA-Z0-9.]+)?$/.test(info.version))
  document.querySelectorAll('[data-product-version]').forEach(node=>{node.textContent=info.version;});
}).catch(()=>{document.querySelectorAll('[data-product-version]').forEach(node=>{node.textContent='版本未获取';});});
