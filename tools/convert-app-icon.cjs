// Offline renderer for Convert-AppIcon.ps1. No dependency on the WPF build.
const fs = require('node:fs');
const path = require('node:path');
const sharp = require(require.resolve('sharp', {
    paths: [path.join(__dirname, '../artifacts/icon-tools')]
}));

const assets = path.join(__dirname, '../src/MagnetometerSystem.App/Assets');
const sizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256];

async function render(size) {
    const name = size <= 32 ? 'Magnetometer-small.svg' : 'Magnetometer.svg';
    const svg = fs.readFileSync(path.join(assets, name), 'utf8');
    // Give librsvg a target viewport before rasterization. Never resize a PNG.
    const source = svg.replace('<svg ', `<svg width="${size}" height="${size}" `);
    const { data, info } = await sharp(Buffer.from(source)).png().toBuffer({ resolveWithObject: true });
    if (info.width !== size || info.height !== size || info.channels !== 4) {
        throw new Error(`${name}: expected ${size} x ${size} RGBA`);
    }
    return data;
}

function packIcon(frames) {
    // ICONDIR followed by one 16-byte ICONDIRENTRY per PNG.
    const header = Buffer.alloc(6 + 16 * frames.length);
    header.writeUInt16LE(1, 2);
    header.writeUInt16LE(frames.length, 4);
    let offset = header.length;
    frames.forEach((frame, index) => {
        const entry = 6 + 16 * index;
        const dimension = sizes[index] === 256 ? 0 : sizes[index];
        header[entry] = header[entry + 1] = dimension;
        header.writeUInt16LE(1, entry + 4);
        header.writeUInt16LE(32, entry + 6);
        header.writeUInt32LE(frame.length, entry + 8);
        header.writeUInt32LE(offset, entry + 12);
        offset += frame.length;
    });
    return Buffer.concat([header, ...frames]);
}

async function main() {
    const png = await render(1024);
    const ico = packIcon(await Promise.all(sizes.map(render)));
    fs.writeFileSync(path.join(assets, 'Magnetometer.png'), png);
    fs.writeFileSync(path.join(assets, 'Magnetometer.ico'), ico);
    console.log(`Generated 1024 px PNG and ICO (${sizes.join(', ')} px).`);
}

main().catch(error => {
    console.error(error);
    process.exitCode = 1;
});
