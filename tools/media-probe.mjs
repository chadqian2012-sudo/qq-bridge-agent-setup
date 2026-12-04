#!/usr/bin/env node
// 统一媒体处理子进程（ffmpeg/ffprobe 封装）。
//
// 为什么单独一个脚本、而不是在桥接里直接调 ffmpeg：
//   1. 解码任意用户上传的媒体是崩溃高发点，放子进程里最坏只丢一条消息；
//   2. 桥接主循环不该被几十秒的解码卡住。
//
// 用法：
//   node tools/media-probe.mjs check                                             → 验证两个解码工具
//   node tools/media-probe.mjs probe    <输入>                                  → 媒体信息
//   node tools/media-probe.mjs frames   <输入> <输出目录> <帧数> [最大边长]       → 均匀抽帧
//   node tools/media-probe.mjs to-image <输入> <输出路径> [png|jpg] [最大边长]    → 转成模型能吃的图片
//   node tools/media-probe.mjs to-wav   <输入> <输出路径> [采样率] [最长秒数]      → 转成单声道 PCM16 WAV
//                                        （给了最长秒数就只取开头那段，用于超长音频的截断识别）
//
// 所有模式都在 stdout 输出一行 JSON，失败输出 {"ok":false,"error":"..."} 并以非 0 退出。

import fs from 'node:fs';
import path from 'node:path';
import { execFile } from 'node:child_process';
import { defaultFfmpegPath, defaultFfprobePath } from '../src/voice-core.js';

const FFMPEG = defaultFfmpegPath();
const FFPROBE = defaultFfprobePath();
const DEFAULT_TIMEOUT_MS = 120000;
// Only decode the downloaded file. Playlist, concat and network demuxers may open other inputs.
const FILE_INPUT = [
  '-protocol_whitelist', 'file',
  '-format_whitelist', [
    'mov,mp4,m4a,3gp,3g2,mj2,matroska,webm,avi,asf,flv,mpeg,mpegts,mpegtsraw,mpegvideo,m4v,h264,hevc,av1,obu',
    'gif,gif_pipe,apng,image2,image2pipe,jpeg_pipe,png_pipe,webp_pipe,webp_anim,bmp_pipe,tiff_pipe,pcx_pipe,ico,jpegxl_pipe,jpegxl_anim',
    'wav,mp3,aac,ogg,flac,amr,amrnb,amrwb,aiff,ac3,eac3,wv,ape,caf',
  ].join(','),
];

function emit(payload, code = 0) {
  fs.writeFileSync(1, `${JSON.stringify(payload)}\n`);
  process.exit(code);
}

function fail(message, extra = {}) {
  emit({ ok: false, error: String(message), ...extra }, 1);
}

function run(bin, args, timeoutMs = DEFAULT_TIMEOUT_MS) {
  return new Promise((resolve) => {
    execFile(bin, args, { timeout: timeoutMs, windowsHide: true, encoding: 'utf8', maxBuffer: 8 * 1024 * 1024 }, (error, stdout, stderr) => {
      if (error) {
        const tail = String(stderr || '').trim().split(/\r?\n/).slice(-3).join(' | ');
        resolve({ ok: false, error: error.killed ? `超时(${timeoutMs}ms)` : String(tail || error.message) });
        return;
      }
      resolve({ ok: true, stdout: String(stdout ?? ''), stderr: String(stderr ?? '') });
    });
  });
}

// FFmpeg's image2 filename probe can mistake animated WebP and APNG for single images.
function animationDemuxer(input) {
  const signature = Buffer.alloc(21);
  const fd = fs.openSync(input, 'r');
  try {
    if (fs.readSync(fd, signature, 0, signature.length, 0) < signature.length) return null;
    if (signature.toString('latin1', 0, 4) === 'RIFF'
        && signature.toString('latin1', 8, 16) === 'WEBPVP8X' && (signature[20] & 2)) return 'webp_anim';
    if (signature.toString('hex', 0, 8) !== '89504e470d0a1a0a') return null;
    // APNG places its animation control chunk before the first image data chunk.
    const size = fs.fstatSync(fd).size;
    for (let pos = 8; pos + 12 <= size;) {
      if (fs.readSync(fd, signature, 0, 8, pos) !== 8) break;
      const length = signature.readUInt32BE(0);
      if (length > size - pos - 12) break;
      const type = signature.toString('latin1', 4, 8);
      if (type === 'acTL' && length === 8) return 'apng';
      if (type === 'IDAT' || type === 'IEND') break;
      pos += length + 12;
    }
    return null;
  } finally { fs.closeSync(fd); }
}

function inputArgs(input, demuxer = animationDemuxer(input)) {
  return [...FILE_INPUT, ...(demuxer ? ['-f', demuxer] : []), '-i', input];
}

async function ffprobeJson(input) {
  const demuxer = animationDemuxer(input);
  const args = inputArgs(input, demuxer);
  const packetTimes = demuxer ? ['-show_packets', '-show_entries', 'packet=pts_time,duration_time:format:stream'] : [];
  const res = await run(FFPROBE, ['-v', 'error', '-print_format', 'json', '-show_format', '-show_streams', ...packetTimes, ...args], 30000);
  if (!res.ok) return { ok: false, error: `ffprobe 失败：${res.error}` };
  try {
    return { ok: true, data: JSON.parse(res.stdout) };
  } catch (error) {
    return { ok: false, error: `ffprobe 输出无法解析：${error?.message ?? error}` };
  }
}

function pickStreams(data) {
  const streams = Array.isArray(data?.streams) ? data.streams : [];
  return {
    streams,
    video: streams.find((s) => s.codec_type === 'video'),
    audio: streams.find((s) => s.codec_type === 'audio'),
  };
}

function classify(data) {
  const { video, audio } = pickStreams(data);
  const format = String(data?.format?.format_name ?? '');
  const codec = String(video?.codec_name ?? '');
  if (format === 'webp_anim' || format === 'apng') return 'animated';
  // 图片容器 vs 视频容器：gif/webp/apng/bmp/tiff/jxl 这些是"单帧或动图"，
  // mov/mp4/mkv/webm/avi/ts 这些是视频。**静默视频没有音轨，不能因此被当成动图**。
  // 注意 avif/heif：它们是 ISOBMFF 容器，ffprobe 报的 format 可能带 mp4 家族名，
  // 但本质是图片，不能当成视频。
  const imageContainer = /gif|webp|apng|png_pipe|jpeg_pipe|image2|bmp|tiff|jxl|jpegxl|ico|pcx|tga|avif|heif|avifs/.test(format)
    || /^(gif|webp|apng|avif|heic)$/.test(codec);
  if (video && audio) return 'video';
  if (video) {
    if (!imageContainer) return 'video';
    const nbFrames = Number(video.nb_frames);
    const duration = Number(data?.format?.duration ?? video?.duration ?? 0) || 0;
    // 动图的判据：明确多帧，或（帧数未知但）有实际时长。静态 WebP/GIF 的时长是 0。
    if (Number.isFinite(nbFrames) && nbFrames > 1) return 'animated';
    if (!Number.isFinite(nbFrames) && duration > 0.05) return 'animated';
    return 'image';
  }
  if (audio) return 'audio';
  return 'unknown';
}

function parseFrameRate(raw) {
  const s = String(raw ?? '');
  const m = /^(\d+)\/(\d+)$/.exec(s);
  if (m) return Number(m[2]) ? Number(m[1]) / Number(m[2]) : 0;
  const n = Number(s);
  return Number.isFinite(n) ? n : 0;
}

function summarize(data) {
  const { video, audio } = pickStreams(data);
  const lastPacket = data?.packets?.at(-1);
  const duration = Number(data?.format?.duration ?? video?.duration ?? audio?.duration)
    || (Number(lastPacket?.pts_time) + Number(lastPacket?.duration_time)) || 0;
  return {
    kind: classify(data),
    format: String(data?.format?.format_name ?? ''),
    duration: Number(duration.toFixed(3)),
    width: Number(video?.width) || 0,
    height: Number(video?.height) || 0,
    videoCodec: String(video?.codec_name ?? ''),
    audioCodec: String(audio?.codec_name ?? ''),
    frames: Number(video?.nb_frames) || data?.packets?.length || 0,
    avgFrameRate: Number(parseFrameRate(video?.avg_frame_rate).toFixed(2)),
    sizeBytes: Number(data?.format?.size) || 0,
  };
}

async function modeProbe(input) {
  if (!fs.existsSync(input)) fail(`输入不存在：${input}`);
  const probed = await ffprobeJson(input);
  if (!probed.ok) fail(probed.error);
  emit({ ok: true, ...summarize(probed.data) });
}

// 均匀抽帧：从 0 开始按 duration/count 均分，最后一帧贴近结尾而不是正好等于结尾
// （部分容器在末尾会返回空帧）。单帧图片只会产出 1 张。
async function modeFrames(input, outDir, countRaw, maxSideRaw) {
  if (!fs.existsSync(input)) fail(`输入不存在：${input}`);
  // 上限放宽到 16：桥接会按视频时长申请 6~12 帧，而这里原本硬限 10，
  // 结果长视频永远只拿到 10 帧（实测 30/90/180 秒的视频都是 10 帧）。
  const count = Math.min(16, Math.max(1, Number(countRaw) || 4));
  const maxSide = Math.min(4096, Math.max(64, Number(maxSideRaw) || 1280));
  const probed = await ffprobeJson(input);
  if (!probed.ok) fail(probed.error);
  const info = summarize(probed.data);
  const source = inputArgs(input);
  fs.mkdirSync(outDir, { recursive: true });
  const times = [];
  if (info.duration > 0.05) {
    const step = info.duration / count;
    for (let i = 0; i < count; i += 1) times.push(Math.min(info.duration - 0.03, i * step));
  } else {
    times.push(0);
  }
  const frames = [];
  // 两种定位方式：`-ss` 放在 `-i` 前是"快速定位"（读关键帧，秒级），放在后面是
  // "精确解码定位"（慢但准）。MPEG-TS/PS 这类容器严格按时间戳找不准关键帧，
  // 快速定位经常只拿到 1~2 帧；所以先用快的，帧数不够再整体重跑一次精确的。
  const extractWith = async (accurate) => {
    const out = [];
    for (let i = 0; i < times.length; i += 1) {
      const file = path.join(outDir, `frame_${String(i).padStart(3, '0')}.jpg`);
      const seek = ['-ss', times[i].toFixed(3)];
      const args = [
        '-hide_banner', '-loglevel', 'error', '-nostdin',
        ...(accurate ? [...source, ...seek] : [...seek, ...source]),
        '-frames:v', '1',
        '-vf', `scale='min(${maxSide},iw)':-2`,
        '-q:v', '3',
        '-y', file,
      ];
      const res = await run(FFMPEG, args, 60000);
      if (res.ok && fs.existsSync(file) && fs.statSync(file).size > 0) {
        out.push({ at: Number(times[i].toFixed(3)), file, bytes: fs.statSync(file).size });
      }
    }
    return out;
  };
  frames.push(...await extractWith(false));
  if (frames.length < times.length) {
    for (const f of frames) { try { fs.unlinkSync(f.file); } catch {} }
    frames.length = 0;
    frames.push(...await extractWith(true));
  }
  if (!frames.length) fail(`抽帧失败：${info.kind} 未产出任何帧`);
  emit({ ok: true, count: frames.length, meta: info, frames });
}

async function modeToImage(input, outPath, formatRaw, maxSideRaw) {
  if (!fs.existsSync(input)) fail(`输入不存在：${input}`);
  const fmt = String(formatRaw || 'jpg').toLowerCase() === 'png' ? 'png' : 'jpg';
  const maxSide = Math.min(4096, Math.max(64, Number(maxSideRaw) || 1600));
  fs.mkdirSync(path.dirname(outPath), { recursive: true });
  const args = [
    '-hide_banner', '-loglevel', 'error', '-nostdin',
    ...inputArgs(input),
    '-frames:v', '1',
    '-vf', `scale='min(${maxSide},iw)':-2`,
  ];
  if (fmt === 'jpg') args.push('-q:v', '3');
  args.push('-y', outPath);
  const res = await run(FFMPEG, args, 60000);
  if (!res.ok) fail(`转码失败：${res.error}`);
  if (!fs.existsSync(outPath) || fs.statSync(outPath).size === 0) fail('转码未产生输出');
  const probed = await ffprobeJson(outPath);
  const info = probed.ok ? summarize(probed.data) : { width: 0, height: 0 };
  emit({ ok: true, out: outPath, bytes: fs.statSync(outPath).size, width: info.width, height: info.height, format: fmt });
}

// ffmpeg 的 wav 封装器默认会写一个 LIST/ISFT 块（编码器名），而 DSH 的语音识别
// 只接受"44 字节标准头、且两个长度字段自洽"的规范 WAV（见 dsh-experimental-speech-to-text
// 的 validateWave）。这里把任意 WAV 重写成最简规范形态：丢注释块、只保留 fmt + data。
function canonicalizeWav(filePath) {
  const buf = fs.readFileSync(filePath);
  if (buf.length < 44 || buf.toString('ascii', 0, 4) !== 'RIFF' || buf.toString('ascii', 8, 12) !== 'WAVE') {
    throw new Error('输出不是 WAV');
  }
  let off = 12;
  let fmt = null;
  let data = null;
  while (off + 8 <= buf.length) {
    const id = buf.toString('ascii', off, off + 4);
    const size = buf.readUInt32LE(off + 4);
    const body = off + 8;
    if (id === 'fmt ') fmt = buf.subarray(body, body + Math.min(size, 16));
    if (id === 'data') { data = buf.subarray(body, Math.min(body + size, buf.length)); break; }
    off = body + size + (size % 2);
  }
  if (!fmt || !data || fmt.length < 16) throw new Error('WAV 缺少 fmt/data 块');
  const padded = data.length % 2 === 0 ? data : Buffer.concat([data, Buffer.alloc(1)]);
  const header = Buffer.alloc(44);
  header.write('RIFF', 0, 'ascii');
  header.writeUInt32LE(36 + padded.length, 4);
  header.write('WAVE', 8, 'ascii');
  header.write('fmt ', 12, 'ascii');
  header.writeUInt32LE(16, 16);
  fmt.copy(header, 20, 0, 16);
  header.write('data', 36, 'ascii');
  header.writeUInt32LE(padded.length, 40);
  fs.writeFileSync(filePath, Buffer.concat([header, padded]));
  return { dataBytes: padded.length, seconds: Number((padded.length / fmt.readUInt32LE(8)).toFixed(3)) };
}

async function modeToWav(input, outPath, rateRaw, maxSecondsRaw) {
  if (!fs.existsSync(input)) fail(`输入不存在：${input}`);
  const rate = Math.min(48000, Math.max(8000, Number(rateRaw) || 16000));
  const maxSeconds = Number(maxSecondsRaw) > 0 ? Math.min(3600, Number(maxSecondsRaw)) : 0;
  fs.mkdirSync(path.dirname(outPath), { recursive: true });
  const args = [
    '-hide_banner', '-loglevel', 'error', '-nostdin',
    ...inputArgs(input),
    '-vn', '-ac', '1', '-ar', String(rate), '-c:a', 'pcm_s16le',
    ...(maxSeconds > 0 ? ['-t', String(maxSeconds)] : []),
    // bitexact 让封装器不再写 ISFT/LIST 元数据块；即便如此仍做一次规范化兜底，
    // 因为不同 ffmpeg 构建在这点上行为不一致。
    '-fflags', '+bitexact',
    '-y', outPath,
  ];
  const res = await run(FFMPEG, args, 60000);
  if (!res.ok) fail(`音频转码失败：${res.error}`);
  if (!fs.existsSync(outPath) || fs.statSync(outPath).size === 0) fail('音频转码未产生输出');
  let canonical;
  try {
    canonical = canonicalizeWav(outPath);
  } catch (error) {
    fail(`WAV 规范化失败：${error?.message ?? error}`);
  }
  emit({ ok: true, out: outPath, sampleRate: rate, channels: 1, bytes: fs.statSync(outPath).size, dataBytes: canonical.dataBytes, seconds: canonical.seconds });
}

const [mode, ...rest] = process.argv.slice(2);
try {
  if (mode === 'check') {
    for (const bin of [FFMPEG, FFPROBE]) {
      const result = await run(bin, ['-version'], 5000);
      if (!result.ok) fail(`${bin} 无法运行：${result.error}`);
    }
    emit({ ok: true });
  } else if (mode === 'probe') await modeProbe(rest[0]);
  else if (mode === 'frames') await modeFrames(rest[0], rest[1], rest[2], rest[3]);
  else if (mode === 'to-image') await modeToImage(rest[0], rest[1], rest[2], rest[3]);
  else if (mode === 'to-wav') await modeToWav(rest[0], rest[1], rest[2], rest[3]);
  else fail(`未知模式：${mode}（可用：check / probe / frames / to-image / to-wav）`);
} catch (error) {
  fail(error?.message ?? error);
}
