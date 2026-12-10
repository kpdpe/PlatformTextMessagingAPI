const fs=require('fs');
const path=require('path');
const dir=path.resolve(__dirname,'../artifacts/gateway-tracking-fix');
const read=name=>JSON.parse(fs.readFileSync(path.join(dir,name),'utf8').replace(/^\uFEFF/,''));
const stable=value=>Array.isArray(value)?value.map(stable):value&&typeof value==='object'
  ?Object.fromEntries(Object.keys(value).sort().map(key=>[key,stable(value[key])])):value;
const actual=read(process.argv[2] || 'prepared-export.json');
delete actual.servers;
for(const stage of ['dev','prod']) {
  const expected=read(stage+'-before.json');
  delete expected.servers;
  for(const [route,file] of [
    ['/organization/{organizationid}/text-messages','text-message-request.vtl'],
    ['/organization/{organizationid}/text-messages/scheduled','text-message-request.vtl'],
    ['/organization/{organizationid}/text-messages/bulk','bulk-text-messages-request.vtl'],
  ]) expected.paths[route].post['x-amazon-apigateway-integration'].requestTemplates['application/json']=fs.readFileSync(path.join(__dirname,file),'utf8');
  if(JSON.stringify(stable(actual))!==JSON.stringify(stable(expected))) throw Error(stage+' deployment contains unexpected changes; do not promote.');
  console.log('PASS '+stage+': prepared deployment changes only the three SMS request templates.');
}
