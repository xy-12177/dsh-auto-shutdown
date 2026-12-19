# Video-derived goodbye mascot

The animation is extracted from the user-supplied
`生成Q版蓝发小女仆绿幕循环动画.mp4` (960x720, 24fps, 145 frames).
The original MP4 is retained outside this plugin repository and is not required
at runtime. Its checksum and the exact crop are recorded in
`video-goodbye/animation.json`.

The footage contains a blue background, graphics and a foreground keyboard,
not a green screen. Frames 16 through 43 contain the useful eye/hand movement.
The runtime sequence plays these original frames forward and then backward,
excluding duplicate endpoints: 54 frames at 24fps (2.25 seconds).
The stored loop is rotated by four frames, so atlas cell 0 is source frame 20.
Playback starts four cells earlier, at source frame 16, to synchronize the
opening eyes and raised palm with the speech bubble.
The fixed half-body crop ends above the occluding keyboard. A 24-source-pixel
smooth alpha transition and a shallow 16-pixel side lift soften the lower edge;
no occluded anatomy is generated.

Alpha mattes are processed offline with
[Anime Segmentation](https://github.com/SkyTNT/anime-segmentation), using the
[Apache-2.0 isnetis.onnx model](https://huggingface.co/skytnt/anime-seg/blob/main/isnetis.onnx).
The model SHA-256 is
`f15622d853e8260172812b657053460e20806f04b9e05147d49af7bed31a6e99`.
Only the derived transparent atlas and JSON metadata ship with the plugin.
The model, source video and development packages are not bundled or loaded
by the exit window.

To rebuild from source, install the development packages `numpy`,
`opencv-python-headless`, `Pillow` and `onnxruntime`, download and verify the
model above, then run:

```powershell
python tools/prepare_goodbye_video.py --source 'path/to/input.mp4' --model 'path/to/isnetis.onnx' --output lib/windows/video-goodbye
```

The renderer uses the original poses with a fixed aspect ratio. It outlines
each pose at atlas resolution, draws the moving waterline over the lower
edge and animates the bubble separately. On exit it moves the whole portrait
behind the wave. Attribution for reused launcher-derived window code remains
in the adjacent LICENSE file.
