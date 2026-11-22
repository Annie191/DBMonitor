'use strict';
const ChartUI=(()=>{
 const models=new WeakMap();
 let active=null;
 const tooltip=document.createElement('div');
 tooltip.id='metricTooltip';tooltip.className='chart-tooltip';tooltip.hidden=true;
 tooltip.setAttribute('role','tooltip');tooltip.setAttribute('aria-live','off');
 tooltip.innerHTML='<div class="chart-tooltip-time"></div><div class="chart-tooltip-row"><i></i><span class="chart-tooltip-name"></span><strong></strong></div><div class="chart-tooltip-note"></div>';
 const help=document.createElement('span');help.id='chartHelp';help.className='chart-sr-only';
 help.textContent='悬停或轻触查看采样；键盘左右方向键切换采样点，Home / End 跳到首尾，Escape 关闭提示。时间为北京时间。';
 const status=document.createElement('span');status.className='chart-sr-only';status.setAttribute('role','status');
 document.body.append(tooltip,help,status);
 const timeLabel=tooltip.querySelector('.chart-tooltip-time'),valueLabel=tooltip.querySelector('strong'),nameLabel=tooltip.querySelector('.chart-tooltip-name'),note=tooltip.querySelector('.chart-tooltip-note'),swatch=tooltip.querySelector('i');
 const timeFormat=new Intl.DateTimeFormat('zh-CN',{timeZone:'Asia/Shanghai',year:'numeric',month:'2-digit',day:'2-digit',hour:'2-digit',minute:'2-digit',second:'2-digit',hour12:false});
 const valueFormat=value=>value.toLocaleString('zh-CN',Math.abs(value)>0&&Math.abs(value)<1?{maximumSignificantDigits:4}:{maximumFractionDigits:3});
 function clear(){
  if(active)active.model.cursor.setAttribute('visibility','hidden');
  active=null;tooltip.hidden=true;status.textContent='';
 }
 function locate(model,clientX,clientY){
  // Invert the actual SVG transform: wide-screen min-height can add letterboxing.
  const matrix=model.svg.getScreenCTM();
  return matrix?new DOMPoint(clientX,clientY).matrixTransform(matrix.inverse()):null;
 }
 function show(model,sample,mode,client=null){
  if(active?.model!==model)clear();
  const {left,top,right,bottom,minT,maxT,max}=model;
  const hasValue=sample.value!=null&&Number.isFinite(sample.value);
  const x=left+(sample.time-minT)/(maxT-minT)*(right-left);
  const y=hasValue?bottom-sample.value/max*(bottom-top):(top+bottom)/2;
  model.cursor.setAttribute('visibility','visible');
  const line=model.cursor.querySelector('line'),dot=model.cursor.querySelector('circle');
  line.setAttribute('x1',x);line.setAttribute('x2',x);
  dot.setAttribute('cx',x);dot.setAttribute('cy',y);dot.setAttribute('visibility',hasValue?'visible':'hidden');
  timeLabel.textContent=timeFormat.format(sample.time)+(sample.gap?' · 查看时间':'');
  nameLabel.textContent=model.name;swatch.style.backgroundColor=model.color;
  valueLabel.textContent=hasValue?`${valueFormat(sample.value)} ${model.unit}`:sample.gap?'无采样':'无有效数据';
  note.textContent=sample.gap?'此时段没有采样，未估算数值':hasValue?'实际采样 · 北京时间':'该采样未取得可计算的指标值';
  tooltip.hidden=false;
  const anchor=mode==='mouse'&&client?client:new DOMPoint(x,y).matrixTransform(model.svg.getScreenCTM());
  const box=tooltip.getBoundingClientRect(),vw=document.documentElement.clientWidth,vh=window.innerHeight;
  const preferredX=anchor.x+16+box.width<=vw-10?anchor.x+16:anchor.x-box.width-16;
  const preferredY=anchor.y-box.height-16>=10?anchor.y-box.height-16:anchor.y+16;
  tooltip.style.left=`${Math.max(10,Math.min(preferredX,vw-box.width-10))}px`;
  tooltip.style.top=`${Math.max(10,Math.min(preferredY,vh-box.height-10))}px`;
  active={model,sample,mode,client};
  if(mode==='keyboard')status.textContent=`${model.name}，${timeLabel.textContent}，${valueLabel.textContent}`;
 }
 function atPointer(model,event,mode='mouse'){
  const client={x:event.clientX,y:event.clientY},pos=locate(model,client.x,client.y);
  const tolerance=4/(model.svg.getScreenCTM()?.a||1);
  if(!pos||pos.x<model.left-tolerance||pos.x>model.right+tolerance||pos.y<model.top-tolerance||pos.y>model.bottom+tolerance){clear();return;}
  const plotX=Math.max(model.left,Math.min(model.right,pos.x));
  const time=model.minT+(plotX-model.left)/(model.right-model.left)*(model.maxT-model.minT),samples=model.samples;
  let lo=0,hi=samples.length;
  while(lo<hi){const mid=(lo+hi)>>1;if(samples[mid].time<time)lo=mid+1;else hi=mid;}
  const before=samples[Math.max(0,lo-1)],after=samples[Math.min(samples.length-1,lo)];
  // Do not present a distant endpoint as a reading in an unsampled outage.
  if(after.time-before.time>180000&&time-before.time>90000&&after.time-time>90000){
   show(model,{time,value:null,gap:true},mode,client);return;
  }
  model.index=Math.max(0,Math.min(samples.length-1,time-before.time<=after.time-time?lo-1:lo));
  show(model,samples[model.index],mode,client);
 }
 function mount(svg,samples,history,catalog){
  const metric=svg.dataset.chartMetric,[name,unit,color]=catalog[metric];
  const [left,top,right,bottom]=svg.dataset.chartBounds.split(' ').map(Number),[minT,maxT]=svg.dataset.chartRange.split(' ').map(Number);
  const model={svg,left,top,right,bottom,minT,maxT,max:Number(svg.dataset.chartMax),name,unit,color,metric,
   key:JSON.stringify([history.targetId,history.hours,metric]),cursor:svg.querySelector('.chart-cursor'),
   samples:samples.map(p=>({time:p.time,value:p.point[metric]==null?null:Number(p.point[metric])})),index:samples.length-1};
  models.set(svg,model);
  svg.addEventListener('pointermove',event=>{if(event.pointerType!=='touch')atPointer(model,event);});
  svg.addEventListener('pointerdown',event=>{if(event.pointerType==='touch')atPointer(model,event,'touch');});
  svg.addEventListener('pointerleave',event=>{if(event.pointerType!=='touch'&&active?.model===model)clear();});
  svg.addEventListener('pointercancel',()=>{if(active?.model===model)clear();});
  svg.addEventListener('focus',()=>{if(active?.model!==model)show(model,model.samples[model.index],'keyboard');});
  svg.addEventListener('blur',()=>{if(active?.model===model)clear();});
  svg.addEventListener('keydown',event=>{
   if(event.key==='Escape'){clear();event.preventDefault();return;}
   if(!['ArrowLeft','ArrowRight','Home','End'].includes(event.key))return;
   event.preventDefault();
   model.index=event.key==='Home'?0:event.key==='End'?model.samples.length-1:Math.max(0,Math.min(model.samples.length-1,model.index+(event.key==='ArrowLeft'?-1:1)));
   show(model,model.samples[model.index],'keyboard');
  });
  return model;
 }
 function bind(root,history,target,hours,catalog,previous=active){
  if(!history||history.targetId!==target||history.hours!==hours){clear();return;}
  const samples=(history.points??[]).map(point=>({point,time:new Date(point.time).getTime()})).filter(p=>Number.isFinite(p.time));
  const charts=samples.length?[...root.querySelectorAll('[data-chart-metric]')].map(svg=>models.get(svg)??mount(svg,samples,history,catalog)):[];
  if(!previous||previous.model.svg.isConnected)return;
  clear();
  const model=charts.find(m=>m.key===previous.model.key);
  if(!model)return;
  if(previous.mode==='mouse'){
   const {x,y}=previous.client;
   if(model.svg.contains(document.elementFromPoint(x,y)))atPointer(model,{clientX:x,clientY:y});
  }else{
   const index=model.samples.findIndex(p=>p.time===previous.sample.time);
   if(index<0)return;
   model.index=index;
   if(previous.mode==='keyboard')model.svg.focus({preventScroll:true});
   show(model,model.samples[index],previous.mode,previous.client);
  }
 }
 document.addEventListener('pointerdown',event=>{if(active&&!active.model.svg.contains(event.target))clear();});
 document.addEventListener('keydown',event=>{if(event.key==='Escape')clear();});
 window.addEventListener('resize',clear);
 window.addEventListener('scroll',clear,true);
 window.addEventListener('blur',clear);
 return {bind,clear,capture:()=>active};
})();
