// AudioWorklet (loaded by actions/pcaudio.js): collects 20 ms of the input as interleaved 16-bit stereo
// and posts each block to the window, which sends it to the server for the Sonos stream.

const toInt16 = (value) => Math.max(-32768, Math.min(32767, Math.round(value * 32767)));

class PcmCapture extends AudioWorkletProcessor {
  constructor() {
    super();
    this.frames = Math.round(sampleRate / 50);
    this.block = new Int16Array(this.frames * 2);
    this.filled = 0;
  }

  process(inputs) {
    const input = inputs[0];
    if (input && input.length > 0) {
      const left = input[0];
      const right = input[1] ?? input[0];
      for (let i = 0; i < left.length; i++) {
        this.block[this.filled * 2] = toInt16(left[i]);
        this.block[(this.filled * 2) + 1] = toInt16(right[i]);
        this.filled++;
        if (this.filled === this.frames) {
          this.port.postMessage(this.block.buffer, [this.block.buffer]);
          this.block = new Int16Array(this.frames * 2);
          this.filled = 0;
        }
      }
    }

    return true;
  }
}

registerProcessor('pcm-capture', PcmCapture);
