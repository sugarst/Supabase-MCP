import {request} from 'node:https';
import assert from 'node:assert/strict';

// Pin the TCP destination but still verify the delegation service DNS identity.
function send(index,path,body,method='POST') {
    return new Promise((resolve,reject)=>{
        const req=request({host:input.hosts[index],servername:'delegation',port:8081,
            path,method,agent:false,headers:{host:'delegation',authorization:'Bearer '+input.token,
            'content-type':'application/json',accept:'application/json, text/event-stream'}},res=>{
            res.resume();
            res.on('end',()=>resolve(res.statusCode));
        });
        req.setTimeout(15000,()=>req.destroy(new Error('timeout')));
        req.on('error',reject);
        req.end(body?JSON.stringify(body):undefined);
    });
}
const login={email:'alice@example.com',password:input.password};
const init={jsonrpc:'2.0',id:1,method:'initialize',params:{protocolVersion:'2025-11-25',
    capabilities:{},clientInfo:{name:'cross',version:'1'}}};
assert.equal(await send(0,'/link',login),204);
assert.equal(await send(1,'/mcp',init),200);
assert.equal(await send(1,'/link',login),409);
const first=input.token;
input.token=input.other;
assert.equal(await send(1,'/link',login),204);
assert.equal(await send(0,'/session',null,'DELETE'),204);
assert.equal(await send(1,'/mcp',init),403);
input.token=first;
assert.equal(await send(1,'/mcp',init),200);
input.token=input.other;
assert.equal(await send(0,'/link',login),204);
assert.equal(await send(1,'/link',null,'DELETE'),204);
assert.equal(await send(0,'/mcp',init),403);
input.token=first;
assert.equal(await send(1,'/mcp',init),403);
console.log('PASS pinned A/B, duplicate conflict, single logout and full unlink across two logins');
