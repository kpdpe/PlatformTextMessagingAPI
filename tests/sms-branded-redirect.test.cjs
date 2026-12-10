const fs = require('fs'), vm = require('vm'), assert = require('node:assert/strict'), crypto = require('crypto');
const sandbox = {};
vm.runInNewContext(fs.readFileSync('deployment/sms-branded-redirect.js', 'utf8'), sandbox);
for (const id of ['00000000-0000-0000-0000-000000000000', 'fc15ab5c-2d6b-4a34-842a-b27ca1696b62', ...Array.from({length:100},()=>crypto.randomUUID())]) {
  const token=Buffer.from(id.replaceAll('-',''),'hex').toString('base64url');
  for(const [path,env] of [['d','dev'],['p','prod']]) {
    const result=sandbox.handler({request:{uri:'/s/'+path+'/'+token,method:'GET',querystring:{url:{value:'https://untrusted.example'}}}});
    assert.equal(result.statusCode,302);
    assert.equal(result.headers.location.value,'https://api.gogiveanywhere.com/'+env+'/sms/l/'+id);
    assert.equal(result.headers['cache-control'].value,'no-store');
  }
}
for(const uri of ['/s/d/invalid','/s/x/AAAAAAAAAAAAAAAAAAAAAA','/s/d/AAAAAAAAAAAAAAAAAAAAAB','/s/d/AAAAAAAAAAAAAAAAAAAAAA/extra'])
  assert.equal(sandbox.handler({request:{uri,method:'GET'}}).statusCode,404);
const legacy={uri:'/legacyCode',method:'GET'};
assert.equal(sandbox.handler({request:legacy}),legacy);
assert.equal(sandbox.handler({request:{uri:'/s/d/AAAAAAAAAAAAAAAAAAAAAA',method:'POST'}}).statusCode,404);
console.log('PASS 204 DEV/PROD token round trips, canonical token validation, destination isolation and legacy passthrough');
