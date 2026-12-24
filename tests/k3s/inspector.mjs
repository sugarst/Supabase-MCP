// Run the actual Inspector CLI over a loopback-only kubectl tunnel.
// Only override this process's DNS for the lab Service. Keep TLS name and CA verification.
import dns from 'node:dns';
import tls from 'node:tls';
import {syncBuiltinESMExports} from 'node:module';
import {readFileSync} from 'node:fs';
import {pathToFileURL} from 'node:url';
const {port,ca,token,args}=JSON.parse(readFileSync(0,'utf8'));
const lookup=dns.lookup;
dns.lookup=function(name,opts,cb){
    if(name!=='delegation')return lookup(name,opts,cb);
    if(typeof opts==='function')return opts(null,'127.0.0.1',4);
    if(opts?.all)return cb(null,[{address:'127.0.0.1',family:4}]);
    cb(null,'127.0.0.1',4);
};
tls.setDefaultCACertificates([ca]);
syncBuiltinESMExports();
const entry='artifacts/p2lab/inspector/node_modules/@modelcontextprotocol/inspector/clients/cli/build/index.js';
process.argv=[process.execPath,entry,'https://delegation:'+port+'/mcp','--transport','http',...args,
    '--header','Authorization: Bearer '+token];
await import(pathToFileURL(entry).href);
