const {chromium}=require(require.resolve("playwright",{paths:[process.argv[2]]}))
const assert=require('node:assert/strict')
const [origin,sample]=process.argv.slice(3)
for (const url of [origin, sample]) {
  const parsed = new URL(url)
  assert.equal(parsed.protocol, 'https:')
  assert.equal(parsed.hostname, 'localhost')
  assert.equal(parsed.origin, url)
}
// Streamable HTTP can return a single JSON response or a stream of server-sent events.
async function mcpResult(response, id) {
  assert.equal(response.status(), 200)
  const body = await response.text()
  const events = body.split(/\r?\n\r?\n/).map(event => event.split(/\r?\n/)
    .filter(line => line.startsWith('data:')).map(line => line.slice(5).trimStart()).join('\n')).filter(Boolean)
  const message = (events.length ? events : [body]).map(value => JSON.parse(value)).find(value => value.id === id)
  assert.ok(message?.result, 'Missing MCP result for request ' + id)
  return message.result
}
async function check(browser) {
  const context=await browser.newContext()
  const page=await context.newPage()
  page.on('response',r=>{if(r.status()>=400)console.log(r.status(),new URL(r.url()).pathname)})
  const api=context.request
  const host=origin+'/api/workable/host'
  assert.equal((await api.get(host)).status(),401)
  assert.equal((await api.get(sample+'/workable/host?fakeAuth=system-admin')).status(),401)
  await page.goto(origin+'/auth/login')
  await page.locator('button[value=alex]').click()
  await page.waitForURL(origin+'/**')
  await page.getByText(/Workable/i).first().waitFor()
  const who=await (await api.get(origin+'/api/workable/identity')).json()
  assert.equal(who.actorId,'alex')
  assert.ok(who.permissions.includes('sample.operations.read-all'), JSON.stringify(who))
  const info=await api.get(host)
  assert.equal(info.status(),200)
  const visible=await info.json()
  assert.ok(visible.systems.length>0)
  const post=(path,data)=>api.post(origin+path,{headers:{Origin:origin},data})
  const hub=await post('/workable/realtime/negotiate?negotiateVersion=1')
  assert.equal(hub.status(),200)
  assert.ok((await hub.json()).connectionToken)
  const mcp=await api.post(origin+'/workable/mcp',{headers:{Origin:origin,Accept:'application/json, text/event-stream'},
      data:{jsonrpc:'2.0',id:1,method:'initialize',params:{protocolVersion:'2025-06-18',capabilities:{},clientInfo:{name:'local',version:'1'}}}})
  const initialized = await mcpResult(mcp, 1)
  assert.ok(initialized.serverInfo)
  const session = mcp.headers()['mcp-session-id']
  assert.ok(session, 'Initialization must return an MCP session through the gateway')
  const protocol = initialized.protocolVersion
  assert.ok(protocol)
  const sendMcp = data => api.post(origin+'/workable/mcp', {
    headers: { Origin:origin, Accept:'application/json, text/event-stream',
      'Mcp-Session-Id':session, 'MCP-Protocol-Version':protocol }, data
  })
  const ready = await sendMcp({jsonrpc:'2.0',method:'notifications/initialized'})
  assert.equal(ready.status(),202)
  const tools = await sendMcp({jsonrpc:'2.0',id:2,method:'tools/list'})
  const catalog = await mcpResult(tools, 2)
  assert.ok(catalog.tools.some(tool => tool.name), 'Expected at least one named tool')
  assert.equal((await post('/api/auth/logout')).status(),204)
  assert.equal((await api.get(host)).status(),401)
  await page.goto(origin+'/auth/login')
  await page.locator('button[value=viewer]').click()
  await page.waitForURL(origin+'/**')
  assert.deepEqual((await (await api.get(host)).json()).systems,[])
  console.log('PASS WorkOS admin, host, SignalR negotiation, MCP initialization and tools/list, logout')
}
;(async()=>{const browser=await chromium.launch({channel:"chrome"});try{await check(browser)}finally{await browser.close()}})().catch(e=>{console.error(e.message);process.exitCode=1})
