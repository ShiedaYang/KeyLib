const fs = require('node:fs');
const path = require('node:path');
const { chromium } = require(process.env.KEYLIB_PLAYWRIGHT_MODULE || 'playwright');
const root = path.resolve(__dirname, '../bin/native-browser-check');
fs.mkdirSync(path.join(root,'tmp'), {recursive:true});
const channel = process.argv[2] || 'chrome';
const title = 'KeyLib 假账号测试 · ' + channel;
const html = `<!doctype html><meta charset="utf-8"><title>${title}</title>
<style>body{font:16px 'Segoe UI',sans-serif;background:#f5f8ff;color:#142746;margin:60px}main{background:white;padding:32px;width:440px;border:1px solid #d7e3f8;border-radius:12px}label{display:block;margin:20px 0 6px}input{display:block;font:18px sans-serif;padding:10px;width:380px}button{margin-top:24px;padding:10px 22px}small{display:block;margin-top:18px}</style>
<main><h1>KeyLib 免扩展测试</h1><p>仅供假账号填写测试，不提交登录。</p>
<form action="/login" id="login"><label for="username">用户名</label><input id="username" name="username" autocomplete="username" autofocus>
<label for="password">密码</label><input id="password" name="password" type="password" autocomplete="current-password"><button type="submit">登录（禁止点击）</button></form>
<small id="status">提交次数：0</small></main>
<script>window.fakeSubmits=0;document.getElementById('login').addEventListener('submit',e=>{e.preventDefault();window.fakeSubmits++;document.getElementById('status').textContent='提交次数：'+window.fakeSubmits});</script>`;
(async()=>{
 const context = await chromium.launchPersistentContext(path.join(root, channel+'-profile'), {
  channel, chromiumSandbox:true, headless:false, viewport:null, acceptDownloads:false,
  args:['--disable-extensions','--disable-background-networking','--disable-component-update','--disable-sync','--no-first-run','--window-size=1100,800'],
  env:{...process.env,TEMP:path.join(root,'tmp'),TMP:path.join(root,'tmp')}
 });
 await context.route('**/*', async route=>{
  if(route.request().url().startsWith('https://keylib.test:8443/')) await route.fulfill({status:200,contentType:'text/html',body:html});
  else await route.abort();
 });
 const page = context.pages()[0] || await context.newPage();
 await page.goto('https://keylib.test:8443/login');
 fs.writeFileSync(path.join(root,channel+'-ready.json'),JSON.stringify({channel,title,url:page.url()}));
 const stop = path.join(root,channel+'-stop');
 const start = Date.now();
 while(!fs.existsSync(stop) && Date.now()-start<3600000) {
  try { if(page.url().startsWith('https://keylib.test:8443/')) {
    const result = await page.evaluate(()=>({user:document.querySelector('#username')?.value,password:document.querySelector('#password')?.value,submits:window.fakeSubmits}));
    fs.writeFileSync(path.join(root,channel+'-result.json'),JSON.stringify(result));
  }} catch{}
  await new Promise(resolve=>setTimeout(resolve,200));
 }
 await context.close();
})().catch(e=>{fs.writeFileSync(path.join(root,channel+'-error.txt'),String(e));process.exitCode=1;});