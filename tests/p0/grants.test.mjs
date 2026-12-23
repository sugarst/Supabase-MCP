// Deterministic negative paths. Run with node --test --test-force-exit in a networkless container.
// Only the upstream identity responses are stubbed. HTTP entry, grants and redemption use the adapter.
import test from 'node:test';
import assert from 'node:assert/strict';
import {createHash,randomBytes,randomUUID} from 'node:crypto';
import {createServer} from 'node:http';

const random=()=>randomBytes(32).toString('hex');
const key=random(), data=random(), bearer=random(), user=randomUUID(), subject=randomUUID(), id=randomUUID();
const issuer='https://identity.invalid',resource='https://mcp.invalid/mcp';
Object.assign(process.env,{ISSUER:issuer,RESOURCE:resource,AUTH_URL:'https://auth.invalid',
    WEB_CLIENT:'desktop',EXCHANGE_CLIENT:'exchange',EXCHANGE_SECRET:random(),WORKLOAD_KEY:key,ANON_KEY:random(),
    ISOLATED_LAB:'1',GATEWAY:'http://127.0.0.1:19080',GENERIC:'http://127.0.0.1:19081'});
let now=Math.floor(Date.now()/1000);
Date.now=()=>now*1000;
let active=true,tenant='original',probe,ref,lookups=0;
const client=globalThis.fetch;
globalThis.fetch=async(url,options)=>{
    const exp=now+50;
    if(url.endsWith('introspect'))return Response.json({active,iss:issuer,sub:subject,sid:'session',azp:'desktop',
        scope:'generic.read order.check',aud:['exchange',resource],exp:now+300,pilot:'enabled'});
    if(url.endsWith('/token')){
        const jti=randomUUID();
        ref=createHash('sha256').update(jti).digest('hex');
        const claims={iss:issuer,azp:'exchange',aud:'order-mcp',jti,sub:subject,scope:'order.check',exp};
        return Response.json({access_token:'fixture.'+Buffer.from(JSON.stringify(claims)).toString('base64url')+'.fixture'});
    }
    if(url.endsWith('/user'))return Response.json({id:user,role:'authenticated',app_metadata:{tenant_id:tenant}});
    if(url.endsWith('?grant_type=password'))return Response.json({access_token:data,expires_at:now+300});
    throw Error('unexpected dependency');
};
createServer((req,res)=>{probe=req.headers;res.end();}).listen(19080,'127.0.0.1');
createServer((req,res)=>{
    assert(req.headers.authorization==='Bearer '+data);
    assert(!req.headers['x-order-workload'] && !req.headers['x-order-grant']);
    lookups++;
    res.end();
}).listen(19081,'127.0.0.1');
await import('../../src/GenericMcp.Delegation/server.mjs');
const send=async(path,headers,body)=> (await client('http://127.0.0.1:'+path,{method:'POST',
    headers:{'content-type':'application/json',...headers},body:JSON.stringify(body)})).status;
const external={authorization:'Bearer '+bearer};
const call=(name,args)=>({jsonrpc:'2.0',method:'tools/call',params:{name,arguments:args}});
async function issue(){
    assert.equal(await send('8081/mcp',external,call('order__check_order',{orderId:id,expectedStatus:'paid'})),200);
    return {'x-order-grant':ref,'x-order-workload':key,'x-order-subject':subject};
}
const read=call('get_orders',{id});
test('workload, subject, tool and order are fixed; concurrent redemption succeeds once',async()=>{
    assert.equal(await send('8081/link',external,{email:'test@example.invalid',password:random()}),204);
    const headers=await issue();
    assert(probe['x-generic-grant'] && probe['x-order-token']);
    assert.equal(await send('8080/mcp',{...headers,'x-order-workload':random()},read),403);
    assert.equal(await send('8080/mcp',{...headers,'x-order-subject':randomUUID()},read),403);
    assert.equal(await send('8080/mcp',headers,call('get_orders',{id:randomUUID()})),403);
    assert.equal(await send('8080/mcp',headers,call('list_orders',{})),403);
    assert.equal(lookups,0);
    const results=await Promise.all([send('8080/mcp',headers,read),send('8080/mcp',headers,read)]);
    assert.deepEqual(results.sort(),[200,403]);
    assert.equal(lookups,1);
});
test('expiry, tenant changes and revocation block outstanding grants',async()=>{
    const a=await issue();
    now+=61;
    assert.equal(await send('8080/mcp',a,read),403);
    const b=await issue();
    tenant='changed';
    assert.equal(await send('8080/mcp',b,read),403);
    tenant='original';
    const c=await issue();
    active=false;
    assert.equal(await send('8080/mcp',c,read),403);
    assert.equal(lookups,1);
});
