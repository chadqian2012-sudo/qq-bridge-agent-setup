#!/usr/bin/env node
// 视频封面帧提取（独立子进程）。
//
// 为什么单独跑一个进程：真正的解码工作由 SnowLuma 自带的 ffmpeg 原生模块
// （native/ffmpeg/ffmpegAddon.<platform>.<arch>.node）完成。原生模块一旦段错误
// 就会带走整个进程 —— 放在子进程里，最坏结果是这一条视频取不到封面，桥接进程
// 和 QQ 消息链路不受影响。
//
// 用法：
//   node tools/video-frame.mjs <视频路径> <输出图片路径> <SnowLuma 原生模块路径>
// 成功时 stdout 输出一行 JSON：
//   {"ok":true,"width":1920,"height":1080,"duration":11.5,"videoCodec":"h264","format":"jpg","imageBytes":93049,"out":"..."}

import fs from 'node:fs';
import path from 'node:path';
import { createRequire } from 'node:module';

function fail(message) {
  process.stdout.write(`${JSON.stringify({ ok: false, error: String(message) })}\n`);
  process.exit(1);
}

const [videoPath, outPath, addonPath] = process.argv.slice(2);
if (!videoPath || !outPath || !addonPath) fail('用法：node tools/video-frame.mjs <视频路径> <输出图片路径> <SnowLuma 原生模块路径>');

// The native API has no demuxer allowlist. Only pass it identifiable, standalone video files.
function hasVideoHeader(file) {
  const header = Buffer.alloc(389);
  const fd = fs.openSync(file, 'r');
  let length;
  try { length = fs.readSync(fd, header, 0, header.length, 0); }
  finally { fs.closeSync(fd); }
  if (length < 16) return false;
  const signature = header.readUInt32BE(0);
  const box = header.toString('latin1', 4, 8);
  if (['ftyp', 'moov', 'mdat', 'wide', 'free', 'skip'].includes(box) && (signature === 1 || signature >= 8)) return true;
  if (header.toString('latin1', 0, 4) === 'RIFF' && header.toString('latin1', 8, 12) === 'AVI ') return true;
  if (signature === 0x1a45dfa3 || signature === 0x464c5601) return true; // Matroska/WebM, FLV
  if (signature === 0x000001ba || signature === 0x000001b0 || signature === 0x000001b3) return true; // MPEG PS/video
  if (header.subarray(0, 16).toString('hex') === '3026b2758e66cf11a6d900aa0062ce6c') return true; // ASF
  if (['GIF87a', 'GIF89a'].includes(header.toString('latin1', 0, 6))) return true;
  return [[0, 188], [4, 192]].some(([start, stride]) => length > start + 2 * stride
    && header[start] === 0x47 && header[start + stride] === 0x47 && header[start + 2 * stride] === 0x47);
}

try {
  if (!fs.existsSync(videoPath)) fail(`视频文件不存在：${videoPath}`);
  if (!hasVideoHeader(videoPath)) fail('无法识别为独立视频文件，无法取封面');
  const addon = createRequire(import.meta.url)(path.resolve(addonPath));
  const info = await addon.getVideoInfo(videoPath);
  const image = info?.image ? Buffer.from(info.image) : null;
  if (!image || !image.length) fail('ffmpeg 未能提取视频封面帧');
  fs.writeFileSync(outPath, image);
  process.stdout.write(`${JSON.stringify({
    ok: true,
    width: Number(info.width) || 0,
    height: Number(info.height) || 0,
    duration: Number(info.duration) || 0,
    videoCodec: String(info.videoCodec ?? ''),
    format: String(info.format ?? ''),
    imageBytes: image.length,
    out: outPath,
  })}\n`);
  process.exit(0);
} catch (error) {
  fail(error?.message ?? error);
}
