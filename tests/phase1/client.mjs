// Executed in the MCP Inspector container with its official TypeScript SDK client.
import {Client} from '@modelcontextprotocol/sdk/client/index.js';
import {StreamableHTTPClientTransport} from '@modelcontextprotocol/sdk/client/streamableHttp.js';
import assert from 'node:assert/strict';
const {URL:endpoint,MODE,OFFSET,PAIR,OTHER} = process.env;
const tokens = JSON.parse(PAIR);
const auth = token => ({Authorization:'Bearer '+token});
for (const token of [null, OTHER]) {
    const result = await fetch(endpoint,{method:'POST',headers:token?auth(token):{}});
    assert.equal(result.status,401);
}
console.log(MODE+' | anonymous and other issuer: 401');
const users = [];
for (const [i,token] of tokens.entries()) {
    const client = new Client({name:'phase1-acceptance',version:'1.0'});
    const transport = new StreamableHTTPClientTransport(new URL(endpoint),{requestInit:{headers:auth(token)}});
    await client.connect(transport);
    assert.equal(transport.sessionId,undefined);
    const {tools} = await client.listTools();
    const names = tools.map(t=>t.name);
    const expected = ['list_tables','list_views','describe_table','list_orders','get_orders','count_orders',
        'export_orders_csv','run_sql','export_table_csv',
        'list_buckets','list_files','invoke_function'];
    if(i===0) expected.push('auth_list_users','insert_orders','update_orders','delete_orders','get_order_operation');
    assert.deepEqual(names.sort(),expected.sort());
    assert.match(tools.find(t=>t.name==='list_orders').description,/订单表/);
    const call = async(name,args={},deny=false)=>{
        const r = await client.callTool({name,arguments:args});
        assert.equal(!!r.isError,deny,name+' unexpected status');
        return r.content[0]?.text;
    };
    const marker='demo-'+(Number(OFFSET)+i);
    assert.match(await call('list_tables'),/orders/);
    const rows=JSON.parse(await call('list_orders'));
    assert.equal(rows.length,1);
    assert.equal(rows[0].status,marker);
    const csv = await call('export_orders_csv');
    assert.equal(csv.trim().split('\n').length,2);
    assert(csv.includes(marker));
    console.log('user '+(i+1)+' | '+names.length+' tools | list_tables -> orders | list_orders -> '+marker+
        ' | export_orders_csv -> 1 row, status='+marker+', amount='+rows[0].amount);
    assert.equal(JSON.parse(await call('count_orders')).count,1);
    const query = "SELECT status FROM public.orders WHERE amount >= 10 ORDER BY status LIMIT 2";
    assert.deepEqual(JSON.parse(await call('run_sql',{sql:query})),[{status:marker}]);
    assert.deepEqual(JSON.parse(await call('run_sql',{sql:'SELECT count(*) FROM orders'})),[{count:1}]);
    await call('run_sql',{sql:'SELECT * FROM mcp_exposed_tables'},true);
    const exported=await call('export_table_csv',{tableName:'orders',columns:'status',where:"status = '"+marker+"'"});
    assert.equal(exported.trim().replaceAll('\r',''),'status\n'+marker);
    assert.deepEqual(JSON.parse(await call('list_buckets')),['mcp-demo']);
    const files=JSON.parse(await call('list_files',{bucket:'mcp-demo'}));
    assert.deepEqual(files.map(f=>f.Name),[marker+'.txt']);
    await call('list_files',{bucket:'other'},true);
    await call('invoke_function',{functionName:'other'},true);
    const response=JSON.parse(await call('invoke_function',{functionName:'whoami',jsonBody:'{"probe":"phase1"}'}));
    assert.equal(response.subject,rows[0].user_id);
    if(i===0) assert(JSON.parse(await call('auth_list_users')).length>=2);
    else {
        await call('auth_list_users',{},true);
        await call('insert_orders',{status:'forbidden'},true);
    }
    console.log('PASS SELECT, CSV, private Storage, Edge JWT, directory '+(i?'denied':'allowed'));
    users.push({client,call,row:rows[0]});
}
for(const [i,user] of users.entries()) {
    const {row} = users[1-i];
    assert.equal(await user.call('get_orders',{id:row.id}),'null');
}

async function write(name,args,requestState,confirm=true,target=endpoint) {
    const params={name,arguments:args,_meta:{
        'io.modelcontextprotocol/protocolVersion':'2026-07-28',
        'io.modelcontextprotocol/clientCapabilities':{elicitation:{form:{}}},
        'io.modelcontextprotocol/clientInfo':{name:'phase1',version:'1.0'}}};
    if(requestState) Object.assign(params,{requestState,inputResponses:{confirm:{action:'accept',content:{confirm}}}});
    const r=await fetch(target,{method:'POST',headers:{...auth(tokens[0]),'Content-Type':'application/json',
        Accept:'application/json, text/event-stream'},body:JSON.stringify({jsonrpc:'2.0',id:1,method:'tools/call',params})});
    const text=await r.text();
    const json=JSON.parse(text.split('\n').find(s=>s.startsWith('data:'))?.slice(5)??text);
    assert(json.result,name+' RPC error');
    return json.result;
}
const {call,row} = users[0];
let order;
for(const name of ['insert_orders','update_orders','delete_orders']){
    const args = name==='insert_orders'?{userId:row.user_id,status:'test',amount:8}:
        name==='update_orders'?{id:order,status:'updated'}:{id:order};
    const first=await write(name,args);
    assert.equal(first.resultType,'input_required');
    const before=await call('list_orders');
    assert.equal((await write(name,args,first.requestState,false)).isError,true);
    assert.equal(await call('list_orders'),before);
    const retry=await write(name,args);
    const result=await write(name,args,retry.requestState,true,process.env.REPLICA);
    assert(!result.isError,name+' failed');
    assert.equal((await write(name,args,retry.requestState)).isError,true);
    const rows=JSON.parse(await call('list_orders'));
    const changed=rows.find(r=>r.id!==row.id);
    if(name==='delete_orders') assert.equal(rows.length,1);
    else {
        assert.equal(changed.status,args.status);
        assert.equal(changed.amount,8);
        order=changed.id;
    }
}
console.log('PASS cross-user get=null, MRTR cancel/accept/cross-replica replay, insert/update/delete');
for(const user of users) await user.client.close();
