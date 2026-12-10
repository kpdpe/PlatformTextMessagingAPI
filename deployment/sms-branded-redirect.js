// CloudFront viewer-request function. Existing non-SMS tinyurl paths pass through.
function handler(event) {
    var request = event.request;
    if (request.uri.indexOf('/s/') !== 0) return request;
    var headers = {
        'cache-control': { value: 'no-store' },
        'referrer-policy': { value: 'no-referrer' }
    };
    var match = /^\/s\/([dp])\/([A-Za-z0-9_-]{21}[AQgw])$/.exec(request.uri);
    if (!match || (request.method !== 'GET' && request.method !== 'HEAD'))
        return { statusCode: 404, headers: headers };
    var alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_';
    var bits = 0, buffer = 0, hex = '';
    for (var i = 0; i < match[2].length; i++) {
        buffer = (buffer << 6) | alphabet.indexOf(match[2][i]);
        bits += 6;
        if (bits >= 8) {
            bits -= 8;
            var value = ((buffer >>> bits) & 255).toString(16);
            hex += value.length === 1 ? '0' + value : value;
        }
    }
    var id = hex.slice(0,8) + '-' + hex.slice(8,12) + '-' + hex.slice(12,16) + '-' + hex.slice(16,20) + '-' + hex.slice(20);
    // No query parameters are forwarded: a caller cannot replace the destination,
    // environment or primary attribution. The existing Lambda validates the link.
    headers.location = { value: 'https://api.gogiveanywhere.com/' +
        (match[1] === 'd' ? 'dev' : 'prod') + '/sms/l/' + id };
    return { statusCode: 302, headers: headers };
}
