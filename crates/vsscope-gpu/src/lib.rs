#[cfg(target_os = "linux")]
mod external_linux;
#[cfg(windows)]
mod external_win32;

use std::ffi::{CStr, CString};
use std::time::Instant;

use ash::vk;
use bytemuck::{Pod, Zeroable};
use thiserror::Error;
use vsscope_proto::{
    AlphaMode, ChromaKernel, CompareMode, CompareParams, CompareSizeAlign, DiffStyle,
    DisplayFilter, DitherMode, FrameColorProps, PlaneViewMode, RenderViewParams, SharedSurfaceInfo,
    ToneMapMode,
};
use vsscope_vs_sys::VsFrameRef;

const WYSIWYG_WGSL: &str = include_str!("wysiwyg.wgsl");
const COMPARE_WGSL: &str = include_str!("compare.wgsl");

#[derive(Debug, Error)]
pub enum GpuError {
    #[error("Failed to load Vulkan loader: {0}")]
    Load(#[from] ash::LoadingError),
    #[error("Vulkan error: {0}")]
    Vk(#[from] vk::Result),
    #[error("No suitable Vulkan physical device found")]
    NoDevice,
    #[error("No suitable Vulkan memory type found")]
    NoMemoryType,
    #[error("WGSL shader compilation failed: {0}")]
    Shader(String),
    #[error("External GPU surface error: {0}")]
    ExternalSurface(String),
}

#[derive(Debug, Clone)]
pub struct GpuAdapterInfo {
    pub index: usize,
    pub name: String,
    pub vendor_id: u32,
    pub device_type: vk::PhysicalDeviceType,
    pub luid: Option<[u8; 8]>,
}

#[repr(C)]
#[derive(Debug, Clone, Copy, Pod, Zeroable)]
struct RenderUniforms {
    width: u32,
    height: u32,
    chroma_w: u32,
    chroma_h: u32,
    color_family: u32,
    bits_per_sample: u32,
    sample_type: u32,
    subsampling_w: u32,
    subsampling_h: u32,
    matrix: i32,
    full_range: u32,
    transfer: i32,
    chroma_location: i32,
    chroma_kernel: u32,
    tone_map_mode: u32,
    plane_mode: u32,
    display_filter: u32,
    dither_mode: u32,
    separate_fields: u32,
    alpha_mode: u32,
    raw_scale: f32,
    target_peak_nits: f32,
    source_peak_nits: f32,
    subpixel_x: f32,
    subpixel_y: f32,
    alpha_raw_scale: f32,
    alpha_max_int: f32,
    alpha_sample_type: u32,
    filter_gain: f32,
    primaries: i32,
    field_based: i32,
    has_alpha_tex: u32,
}

#[repr(C)]
#[derive(Debug, Clone, Copy, Pod, Zeroable)]
struct CompareUniforms {
    out_w: u32,
    out_h: u32,
    a_w: u32,
    a_h: u32,
    b_w: u32,
    b_h: u32,
    mode: u32,
    diff_style: u32,
    blink_show_b: u32,
    size_align: u32,
    split_ratio: f32,
    diff_gain: f32,
}

#[derive(Clone, PartialEq)]
struct SlotRenderKey {
    generation: u64,
    output_index: i32,
    frame_number: u32,
    has_alpha: bool,
    view: RenderViewParams,
}

struct HostBuffer {
    buffer: vk::Buffer,
    memory: vk::DeviceMemory,
    size: u64,
    mapped: *mut u8,
}

impl HostBuffer {
    unsafe fn create(
        device: &ash::Device,
        mem_props: &vk::PhysicalDeviceMemoryProperties,
        size: u64,
        usage: vk::BufferUsageFlags,
        prefer_cached: bool,
        prefer_large_vram: bool,
    ) -> Result<Self, GpuError> {
        let size = size.max(256);
        let buffer = unsafe {
            device.create_buffer(
                &vk::BufferCreateInfo::default()
                    .size(size)
                    .usage(usage)
                    .sharing_mode(vk::SharingMode::EXCLUSIVE),
                None,
            )?
        };
        let reqs = unsafe { device.get_buffer_memory_requirements(buffer) };
        let base_flags =
            vk::MemoryPropertyFlags::HOST_VISIBLE | vk::MemoryPropertyFlags::HOST_COHERENT;
        // Prefer DEVICE_LOCAL|HOST_VISIBLE only when heap >= 512 MB (ReBAR / UMA),
        // never exhausting non-ReBAR NVIDIA 256 MB BAR1.
        let Some(mem_type) = (if prefer_large_vram {
            find_memory_type_with_min_heap(
                mem_props,
                reqs.memory_type_bits,
                base_flags | vk::MemoryPropertyFlags::DEVICE_LOCAL,
                512 * 1024 * 1024,
            )
            .or_else(|| find_memory_type(mem_props, reqs.memory_type_bits, base_flags))
        } else if prefer_cached {
            find_memory_type(
                mem_props,
                reqs.memory_type_bits,
                base_flags | vk::MemoryPropertyFlags::HOST_CACHED,
            )
            .or_else(|| find_memory_type(mem_props, reqs.memory_type_bits, base_flags))
        } else {
            find_memory_type(mem_props, reqs.memory_type_bits, base_flags)
        }) else {
            unsafe { device.destroy_buffer(buffer, None) };
            return Err(GpuError::NoMemoryType);
        };

        let memory = match unsafe {
            device.allocate_memory(
                &vk::MemoryAllocateInfo::default()
                    .allocation_size(reqs.size)
                    .memory_type_index(mem_type),
                None,
            )
        } {
            Ok(m) => m,
            Err(e) => {
                unsafe { device.destroy_buffer(buffer, None) };
                return Err(GpuError::Vk(e));
            }
        };
        if let Err(e) = unsafe { device.bind_buffer_memory(buffer, memory, 0) } {
            unsafe {
                device.destroy_buffer(buffer, None);
                device.free_memory(memory, None);
            }
            return Err(GpuError::Vk(e));
        }
        let mapped = match unsafe { device.map_memory(memory, 0, size, vk::MemoryMapFlags::empty()) } {
            Ok(p) => p as *mut u8,
            Err(e) => {
                unsafe {
                    device.destroy_buffer(buffer, None);
                    device.free_memory(memory, None);
                }
                return Err(GpuError::Vk(e));
            }
        };

        Ok(Self {
            buffer,
            memory,
            size,
            mapped,
        })
    }

    unsafe fn destroy(&mut self, device: &ash::Device) {
        if !self.mapped.is_null() {
            unsafe { device.unmap_memory(self.memory) };
            self.mapped = std::ptr::null_mut();
        }
        unsafe {
            device.destroy_buffer(self.buffer, None);
            device.free_memory(self.memory, None);
        }
    }
}

struct DeviceImage2D {
    image: vk::Image,
    view: vk::ImageView,
    memory: vk::DeviceMemory,
    width: u32,
    height: u32,
    format: vk::Format,
    layout: vk::ImageLayout,
}

impl DeviceImage2D {
    unsafe fn create(
        device: &ash::Device,
        mem_props: &vk::PhysicalDeviceMemoryProperties,
        width: u32,
        height: u32,
        format: vk::Format,
        usage: vk::ImageUsageFlags,
    ) -> Result<Self, GpuError> {
        let image = unsafe {
            device.create_image(
                &vk::ImageCreateInfo::default()
                    .image_type(vk::ImageType::TYPE_2D)
                    .format(format)
                    .extent(vk::Extent3D {
                        width: width.max(1),
                        height: height.max(1),
                        depth: 1,
                    })
                    .mip_levels(1)
                    .array_layers(1)
                    .samples(vk::SampleCountFlags::TYPE_1)
                    .tiling(vk::ImageTiling::OPTIMAL)
                    .usage(usage)
                    .sharing_mode(vk::SharingMode::EXCLUSIVE)
                    .initial_layout(vk::ImageLayout::UNDEFINED),
                None,
            )?
        };
        let reqs = unsafe { device.get_image_memory_requirements(image) };
        let Some(mem_type) = find_memory_type(
            mem_props,
            reqs.memory_type_bits,
            vk::MemoryPropertyFlags::DEVICE_LOCAL,
        )
        .or_else(|| find_memory_type(mem_props, reqs.memory_type_bits, vk::MemoryPropertyFlags::empty()))
        else {
            unsafe { device.destroy_image(image, None) };
            return Err(GpuError::NoMemoryType);
        };

        let memory = match unsafe {
            device.allocate_memory(
                &vk::MemoryAllocateInfo::default()
                    .allocation_size(reqs.size)
                    .memory_type_index(mem_type),
                None,
            )
        } {
            Ok(m) => m,
            Err(e) => {
                unsafe { device.destroy_image(image, None) };
                return Err(GpuError::Vk(e));
            }
        };
        if let Err(e) = unsafe { device.bind_image_memory(image, memory, 0) } {
            unsafe {
                device.destroy_image(image, None);
                device.free_memory(memory, None);
            }
            return Err(GpuError::Vk(e));
        }

        let view = match unsafe {
            device.create_image_view(
                &vk::ImageViewCreateInfo::default()
                    .image(image)
                    .view_type(vk::ImageViewType::TYPE_2D)
                    .format(format)
                    .subresource_range(color_subresource_range()),
                None,
            )
        } {
            Ok(v) => v,
            Err(e) => {
                unsafe {
                    device.destroy_image(image, None);
                    device.free_memory(memory, None);
                }
                return Err(GpuError::Vk(e));
            }
        };

        Ok(Self {
            image,
            view,
            memory,
            width: width.max(1),
            height: height.max(1),
            format,
            layout: vk::ImageLayout::UNDEFINED,
        })
    }

    fn matches(&self, width: u32, height: u32, format: vk::Format) -> bool {
        self.width == width.max(1) && self.height == height.max(1) && self.format == format
    }

    unsafe fn destroy(&mut self, device: &ash::Device) {
        unsafe {
            device.destroy_image_view(self.view, None);
            device.destroy_image(self.image, None);
            device.free_memory(self.memory, None);
        }
    }
}

pub struct CompareSlotInput<'a> {
    pub frame: &'a VsFrameRef,
    pub alpha_frame: Option<&'a VsFrameRef>,
    pub key: (u64, i32, u32),
    pub color: &'a FrameColorProps,
    pub view: &'a RenderViewParams,
}

pub struct ComparePatchesOutput {
    pub width: u32,
    pub height: u32,
    pub rgba_a: Vec<u8>,
    pub rgba_b: Vec<u8>,
    pub center_a: [u8; 3],
    pub center_b: [u8; 3],
}

pub struct GpuRenderTimings {
    pub upload_ms: f64,
    pub dispatch_ms: f64,
    pub gpu_kernel_ms: f64,
    pub total_ms: f64,
    pub external_surface: Option<SharedSurfaceInfo>,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Fp16Target {
    None,
    SlotA,
    SlotB,
    Pinned,
}

pub struct VulkanVideoPipeline {
    _entry: ash::Entry,
    instance: ash::Instance,
    device: ash::Device,
    queue: vk::Queue,
    command_pool: vk::CommandPool,
    command_buffer: vk::CommandBuffer,
    fence: vk::Fence,
    query_pool: vk::QueryPool,
    timestamp_supported: bool,
    timestamp_period_ns: f32,
    mem_props: vk::PhysicalDeviceMemoryProperties,

    desc_set_layout: vk::DescriptorSetLayout,
    pipeline_layout: vk::PipelineLayout,
    pipeline: vk::Pipeline,
    pipeline_fp16: vk::Pipeline,
    compare_desc_layout: vk::DescriptorSetLayout,
    compare_pipeline_layout: vk::PipelineLayout,
    compare_pipeline: vk::Pipeline,
    desc_pool: vk::DescriptorPool,
    desc_sets: [vk::DescriptorSet; 2],
    compare_desc_set: vk::DescriptorSet,

    uniform_buf: HostBuffer,
    compare_uniform_buf: HostBuffer,
    staging_buf: HostBuffer,
    readback_buf: HostBuffer,
    plane_banks: [[DeviceImage2D; 3]; 2],
    alpha_banks: [DeviceImage2D; 2],
    out_img: DeviceImage2D,
    export_img: DeviceImage2D,
    slot_a_img: DeviceImage2D,
    slot_b_img: DeviceImage2D,
    pinned_img: Option<DeviceImage2D>,
    pinned_valid: bool,
    slot_a_key: Option<SlotRenderKey>,
    slot_b_key: Option<SlotRenderKey>,
    bound_out_views: [vk::ImageView; 2],
    bound_compare_views: (vk::ImageView, vk::ImageView, vk::ImageView),

    #[cfg(windows)]
    ext_allocator: Option<external_win32::Win32SharedAllocator>,
    #[cfg(windows)]
    ext_surface: Option<external_win32::Win32SharedSurface>,
    next_surface_id: u64,
    ui_pid: Option<u32>,

    pub gpu_name: String,
    pub gpu_luid: Option<[u8; 8]>,
    pub external_memory_supported: bool,
    pub validation_enabled: bool,
    last_uploaded_keys: [Option<(u64, u32, u32, u8)>; 2],
    last_out_is_external: bool,
    last_out_dims: (u32, u32),
}

impl VulkanVideoPipeline {
    pub fn enumerate_gpus() -> Result<Vec<GpuAdapterInfo>, GpuError> {
        let entry = unsafe { ash::Entry::load()? };
        let app_info = vk::ApplicationInfo::default()
            .application_name(c"VSScope")
            .api_version(vk::make_api_version(0, 1, 3, 0));
        let instance = unsafe {
            entry.create_instance(&vk::InstanceCreateInfo::default().application_info(&app_info), None)?
        };
        let devices = match unsafe { instance.enumerate_physical_devices() } {
            Ok(d) => d,
            Err(e) => {
                unsafe { instance.destroy_instance(None) };
                return Err(e.into());
            }
        };
        let mut out = Vec::with_capacity(devices.len());
        for (index, pd) in devices.into_iter().enumerate() {
            let mut id_props = vk::PhysicalDeviceIDProperties::default();
            let mut props2 = vk::PhysicalDeviceProperties2::default().push_next(&mut id_props);
            unsafe { instance.get_physical_device_properties2(pd, &mut props2) };
            let props = props2.properties;
            let name = unsafe { CStr::from_ptr(props.device_name.as_ptr()) }
                .to_string_lossy()
                .into_owned();
            out.push(GpuAdapterInfo {
                index,
                name,
                vendor_id: props.vendor_id,
                device_type: props.device_type,
                luid: (id_props.device_luid_valid != 0).then_some(id_props.device_luid),
            });
        }
        unsafe { instance.destroy_instance(None) };
        Ok(out)
    }

    pub fn new(preferred_luid: Option<[u8; 8]>) -> Result<Self, GpuError> {
        Self::new_with_options(preferred_luid, None, None)
    }

    pub fn new_for_ui(preferred_luid: Option<[u8; 8]>, ui_pid: Option<u32>) -> Result<Self, GpuError> {
        Self::new_with_options(preferred_luid, None, ui_pid)
    }

    pub fn new_for_adapter_index(adapter_index: usize) -> Result<Self, GpuError> {
        Self::new_with_options(None, Some(adapter_index), None)
    }

    fn new_with_options(
        preferred_luid: Option<[u8; 8]>,
        forced_index: Option<usize>,
        ui_pid: Option<u32>,
    ) -> Result<Self, GpuError> {
        #[derive(Default)]
        struct InitCleanup {
            instance: Option<ash::Instance>,
            device: Option<ash::Device>,
            command_pool: Option<vk::CommandPool>,
            fence: Option<vk::Fence>,
            query_pool: Option<vk::QueryPool>,
            shader_modules: Vec<vk::ShaderModule>,
            desc_set_layout: Option<vk::DescriptorSetLayout>,
            pipeline_layout: Option<vk::PipelineLayout>,
            compare_desc_layout: Option<vk::DescriptorSetLayout>,
            compare_pipeline_layout: Option<vk::PipelineLayout>,
            pipelines: Vec<vk::Pipeline>,
            desc_pool: Option<vk::DescriptorPool>,
            uniform_buf: Option<HostBuffer>,
            compare_uniform_buf: Option<HostBuffer>,
            staging_buf: Option<HostBuffer>,
            readback_buf: Option<HostBuffer>,
            plane_bank_0: Vec<DeviceImage2D>,
            plane_bank_1: Vec<DeviceImage2D>,
            alpha_banks: Vec<DeviceImage2D>,
            out_img: Option<DeviceImage2D>,
            export_img: Option<DeviceImage2D>,
            slot_a_img: Option<DeviceImage2D>,
            slot_b_img: Option<DeviceImage2D>,
        }

        impl Drop for InitCleanup {
            fn drop(&mut self) {
                unsafe {
                    if let Some(dev) = self.device.take() {
                        for img in &mut self.plane_bank_0 {
                            img.destroy(&dev);
                        }
                        for img in &mut self.plane_bank_1 {
                            img.destroy(&dev);
                        }
                        for img in &mut self.alpha_banks {
                            img.destroy(&dev);
                        }
                        if let Some(mut img) = self.out_img.take() {
                            img.destroy(&dev);
                        }
                        if let Some(mut img) = self.export_img.take() {
                            img.destroy(&dev);
                        }
                        if let Some(mut img) = self.slot_a_img.take() {
                            img.destroy(&dev);
                        }
                        if let Some(mut img) = self.slot_b_img.take() {
                            img.destroy(&dev);
                        }
                        if let Some(mut buf) = self.uniform_buf.take() {
                            buf.destroy(&dev);
                        }
                        if let Some(mut buf) = self.compare_uniform_buf.take() {
                            buf.destroy(&dev);
                        }
                        if let Some(mut buf) = self.staging_buf.take() {
                            buf.destroy(&dev);
                        }
                        if let Some(mut buf) = self.readback_buf.take() {
                            buf.destroy(&dev);
                        }
                        if let Some(pool) = self.desc_pool.take() {
                            dev.destroy_descriptor_pool(pool, None);
                        }
                        for p in self.pipelines.drain(..) {
                            dev.destroy_pipeline(p, None);
                        }
                        for sm in self.shader_modules.drain(..) {
                            dev.destroy_shader_module(sm, None);
                        }
                        if let Some(l) = self.compare_pipeline_layout.take() {
                            dev.destroy_pipeline_layout(l, None);
                        }
                        if let Some(l) = self.compare_desc_layout.take() {
                            dev.destroy_descriptor_set_layout(l, None);
                        }
                        if let Some(l) = self.pipeline_layout.take() {
                            dev.destroy_pipeline_layout(l, None);
                        }
                        if let Some(l) = self.desc_set_layout.take() {
                            dev.destroy_descriptor_set_layout(l, None);
                        }
                        if let Some(qp) = self.query_pool.take() {
                            dev.destroy_query_pool(qp, None);
                        }
                        if let Some(f) = self.fence.take() {
                            dev.destroy_fence(f, None);
                        }
                        if let Some(cp) = self.command_pool.take() {
                            dev.destroy_command_pool(cp, None);
                        }
                        dev.destroy_device(None);
                    }
                    if let Some(inst) = self.instance.take() {
                        inst.destroy_instance(None);
                    }
                }
            }
        }

        let entry = unsafe { ash::Entry::load()? };
        let want_validation = std::env::var("VSSCOPE_VK_VALIDATION").is_ok_and(|v| v == "1")
            || cfg!(debug_assertions);
        let validation_layer = c"VK_LAYER_KHRONOS_validation";
        let validation_enabled = want_validation
            && unsafe { entry.enumerate_instance_layer_properties() }
                .map(|layers| {
                    layers
                        .iter()
                        .any(|l| unsafe { CStr::from_ptr(l.layer_name.as_ptr()) } == validation_layer)
                })
                .unwrap_or(false);
        let enabled_layers: Vec<*const i8> = validation_enabled
            .then_some(validation_layer.as_ptr())
            .into_iter()
            .collect();

        let app_info = vk::ApplicationInfo::default()
            .application_name(c"VSScope")
            .api_version(vk::make_api_version(0, 1, 3, 0));
        let mut init = InitCleanup::default();
        init.instance = Some(unsafe {
            entry.create_instance(
                &vk::InstanceCreateInfo::default()
                    .application_info(&app_info)
                    .enabled_layer_names(&enabled_layers),
                None,
            )?
        });

        let physical_devices = unsafe {
            init.instance
                .as_ref()
                .expect("instance")
                .enumerate_physical_devices()?
        };
        let mut chosen = None;
        let mut chosen_score = -1i32;

        for (index, pd) in physical_devices.into_iter().enumerate() {
            if forced_index.is_some_and(|want| want != index) {
                continue;
            }
            let inst = init.instance.as_ref().expect("instance");
            let mut id_props = vk::PhysicalDeviceIDProperties::default();
            let mut props2 = vk::PhysicalDeviceProperties2::default().push_next(&mut id_props);
            unsafe { inst.get_physical_device_properties2(pd, &mut props2) };
            let props = props2.properties;
            let luid = (id_props.device_luid_valid != 0).then_some(id_props.device_luid);

            let q_families = unsafe { inst.get_physical_device_queue_family_properties(pd) };
            let Some(q_idx) = q_families
                .iter()
                .position(|q| q.queue_flags.contains(vk::QueueFlags::COMPUTE))
            else {
                continue;
            };

            let mut score = match props.device_type {
                vk::PhysicalDeviceType::DISCRETE_GPU => 100,
                vk::PhysicalDeviceType::INTEGRATED_GPU => 50,
                _ => 10,
            };
            if preferred_luid.is_some() && preferred_luid == luid {
                score += 1000;
            }
            if score > chosen_score {
                chosen_score = score;
                let name = unsafe { CStr::from_ptr(props.device_name.as_ptr()) }
                    .to_string_lossy()
                    .into_owned();
                chosen = Some((
                    pd,
                    q_idx as u32,
                    name,
                    luid,
                    q_families[q_idx].timestamp_valid_bits > 0,
                    props.limits.timestamp_period,
                ));
            }
        }

        let (physical_device, queue_family_index, gpu_name, gpu_luid, timestamp_supported, timestamp_period_ns) =
            chosen.ok_or(GpuError::NoDevice)?;

        let exts = unsafe {
            init.instance
                .as_ref()
                .expect("instance")
                .enumerate_device_extension_properties(physical_device)?
        };
        let has_ext = |target: &CStr| {
            exts.iter()
                .any(|e| unsafe { CStr::from_ptr(e.extension_name.as_ptr()) } == target)
        };

        let mut enabled_exts = Vec::new();
        #[cfg(windows)]
        let external_memory_supported = {
            let ok = has_ext(ash::khr::external_memory_win32::NAME)
                && has_ext(ash::khr::win32_keyed_mutex::NAME);
            if ok {
                enabled_exts.push(ash::khr::external_memory_win32::NAME.as_ptr());
                enabled_exts.push(ash::khr::win32_keyed_mutex::NAME.as_ptr());
            }
            ok
        };
        #[cfg(not(windows))]
        let external_memory_supported = {
            let ok = has_ext(ash::khr::external_memory_fd::NAME)
                && has_ext(ash::ext::external_memory_dma_buf::NAME);
            if ok {
                enabled_exts.push(ash::khr::external_memory_fd::NAME.as_ptr());
                enabled_exts.push(ash::ext::external_memory_dma_buf::NAME.as_ptr());
            }
            ok
        };

        let priorities = [1.0f32];
        let queue_info = vk::DeviceQueueCreateInfo::default()
            .queue_family_index(queue_family_index)
            .queue_priorities(&priorities);
        init.device = Some(unsafe {
            init.instance
                .as_ref()
                .expect("instance")
                .create_device(
                    physical_device,
                    &vk::DeviceCreateInfo::default()
                        .queue_create_infos(std::slice::from_ref(&queue_info))
                        .enabled_extension_names(&enabled_exts),
                    None,
                )?
        });
        let queue = unsafe {
            init.device
                .as_ref()
                .expect("device")
                .get_device_queue(queue_family_index, 0)
        };
        let mem_props = unsafe {
            init.instance
                .as_ref()
                .expect("instance")
                .get_physical_device_memory_properties(physical_device)
        };

        let command_pool = unsafe {
            init.device.as_ref().expect("device").create_command_pool(
                &vk::CommandPoolCreateInfo::default()
                    .queue_family_index(queue_family_index)
                    .flags(vk::CommandPoolCreateFlags::RESET_COMMAND_BUFFER),
                None,
            )?
        };
        init.command_pool = Some(command_pool);
        let command_buffer = unsafe {
            init.device
                .as_ref()
                .expect("device")
                .allocate_command_buffers(
                    &vk::CommandBufferAllocateInfo::default()
                        .command_pool(command_pool)
                        .level(vk::CommandBufferLevel::PRIMARY)
                        .command_buffer_count(1),
                )?
        }[0];
        init.fence = Some(unsafe {
            init.device
                .as_ref()
                .expect("device")
                .create_fence(&vk::FenceCreateInfo::default(), None)?
        });
        init.query_pool = Some(unsafe {
            init.device.as_ref().expect("device").create_query_pool(
                &vk::QueryPoolCreateInfo::default()
                    .query_type(vk::QueryType::TIMESTAMP)
                    .query_count(2),
                None,
            )?
        });

        let spv_words = compile_wgsl_to_spirv(WYSIWYG_WGSL)?;
        let shader_module = unsafe {
            init.device.as_ref().expect("device").create_shader_module(
                &vk::ShaderModuleCreateInfo::default().code(&spv_words),
                None,
            )?
        };
        init.shader_modules.push(shader_module);
        let fp16_wgsl = WYSIWYG_WGSL.replace("rgba8unorm", "rgba16float");
        let fp16_spv = compile_wgsl_to_spirv(&fp16_wgsl)?;
        let shader_module_fp16 = unsafe {
            init.device.as_ref().expect("device").create_shader_module(
                &vk::ShaderModuleCreateInfo::default().code(&fp16_spv),
                None,
            )?
        };
        init.shader_modules.push(shader_module_fp16);
        let compare_spv = compile_wgsl_to_spirv(COMPARE_WGSL)?;
        let compare_shader = unsafe {
            init.device.as_ref().expect("device").create_shader_module(
                &vk::ShaderModuleCreateInfo::default().code(&compare_spv),
                None,
            )?
        };
        init.shader_modules.push(compare_shader);

        let binding_types = [
            vk::DescriptorType::UNIFORM_BUFFER,
            vk::DescriptorType::SAMPLED_IMAGE,
            vk::DescriptorType::SAMPLED_IMAGE,
            vk::DescriptorType::SAMPLED_IMAGE,
            vk::DescriptorType::STORAGE_IMAGE,
            vk::DescriptorType::SAMPLED_IMAGE,
        ];
        let bindings: Vec<_> = binding_types
            .iter()
            .enumerate()
            .map(|(i, &ty)| {
                vk::DescriptorSetLayoutBinding::default()
                    .binding(i as u32)
                    .descriptor_type(ty)
                    .descriptor_count(1)
                    .stage_flags(vk::ShaderStageFlags::COMPUTE)
            })
            .collect();

        let desc_set_layout = unsafe {
            init.device
                .as_ref()
                .expect("device")
                .create_descriptor_set_layout(
                    &vk::DescriptorSetLayoutCreateInfo::default().bindings(&bindings),
                    None,
                )?
        };
        init.desc_set_layout = Some(desc_set_layout);
        let pipeline_layout = unsafe {
            init.device.as_ref().expect("device").create_pipeline_layout(
                &vk::PipelineLayoutCreateInfo::default()
                    .set_layouts(std::slice::from_ref(&desc_set_layout)),
                None,
            )?
        };
        init.pipeline_layout = Some(pipeline_layout);

        let compare_binding_types = [
            vk::DescriptorType::UNIFORM_BUFFER,
            vk::DescriptorType::SAMPLED_IMAGE,
            vk::DescriptorType::SAMPLED_IMAGE,
            vk::DescriptorType::STORAGE_IMAGE,
        ];
        let compare_bindings: Vec<_> = compare_binding_types
            .iter()
            .enumerate()
            .map(|(i, &ty)| {
                vk::DescriptorSetLayoutBinding::default()
                    .binding(i as u32)
                    .descriptor_type(ty)
                    .descriptor_count(1)
                    .stage_flags(vk::ShaderStageFlags::COMPUTE)
            })
            .collect();
        let compare_desc_layout = unsafe {
            init.device
                .as_ref()
                .expect("device")
                .create_descriptor_set_layout(
                    &vk::DescriptorSetLayoutCreateInfo::default().bindings(&compare_bindings),
                    None,
                )?
        };
        init.compare_desc_layout = Some(compare_desc_layout);
        let compare_pipeline_layout = unsafe {
            init.device.as_ref().expect("device").create_pipeline_layout(
                &vk::PipelineLayoutCreateInfo::default()
                    .set_layouts(std::slice::from_ref(&compare_desc_layout)),
                None,
            )?
        };
        init.compare_pipeline_layout = Some(compare_pipeline_layout);

        let entry_name = CString::new("main").expect("valid C string");
        let pipe_infos = [
            vk::ComputePipelineCreateInfo::default()
                .stage(
                    vk::PipelineShaderStageCreateInfo::default()
                        .stage(vk::ShaderStageFlags::COMPUTE)
                        .module(shader_module)
                        .name(&entry_name),
                )
                .layout(pipeline_layout),
            vk::ComputePipelineCreateInfo::default()
                .stage(
                    vk::PipelineShaderStageCreateInfo::default()
                        .stage(vk::ShaderStageFlags::COMPUTE)
                        .module(shader_module_fp16)
                        .name(&entry_name),
                )
                .layout(pipeline_layout),
            vk::ComputePipelineCreateInfo::default()
                .stage(
                    vk::PipelineShaderStageCreateInfo::default()
                        .stage(vk::ShaderStageFlags::COMPUTE)
                        .module(compare_shader)
                        .name(&entry_name),
                )
                .layout(compare_pipeline_layout),
        ];
        let pipelines = unsafe {
            init.device
                .as_ref()
                .expect("device")
                .create_compute_pipelines(vk::PipelineCache::null(), &pipe_infos, None)
                .map_err(|(_, e)| GpuError::Vk(e))?
        };
        init.pipelines = pipelines;
        unsafe {
            let dev = init.device.as_ref().expect("device");
            for sm in init.shader_modules.drain(..) {
                dev.destroy_shader_module(sm, None);
            }
        }

        let pool_sizes = [
            vk::DescriptorPoolSize {
                ty: vk::DescriptorType::UNIFORM_BUFFER,
                descriptor_count: 3,
            },
            vk::DescriptorPoolSize {
                ty: vk::DescriptorType::SAMPLED_IMAGE,
                descriptor_count: 10,
            },
            vk::DescriptorPoolSize {
                ty: vk::DescriptorType::STORAGE_IMAGE,
                descriptor_count: 3,
            },
        ];
        let desc_pool = unsafe {
            init.device
                .as_ref()
                .expect("device")
                .create_descriptor_pool(
                    &vk::DescriptorPoolCreateInfo::default()
                        .max_sets(3)
                        .pool_sizes(&pool_sizes),
                    None,
                )?
        };
        init.desc_pool = Some(desc_pool);
        let layouts = [desc_set_layout, desc_set_layout, compare_desc_layout];
        let sets = unsafe {
            init.device
                .as_ref()
                .expect("device")
                .allocate_descriptor_sets(
                    &vk::DescriptorSetAllocateInfo::default()
                        .descriptor_pool(desc_pool)
                        .set_layouts(&layouts),
                )?
        };
        let desc_sets = [sets[0], sets[1]];
        let compare_desc_set = sets[2];

        init.uniform_buf = Some(unsafe {
            HostBuffer::create(
                init.device.as_ref().expect("device"),
                &mem_props,
                std::mem::size_of::<RenderUniforms>() as u64,
                vk::BufferUsageFlags::UNIFORM_BUFFER,
                false,
                true,
            )?
        });
        init.compare_uniform_buf = Some(unsafe {
            HostBuffer::create(
                init.device.as_ref().expect("device"),
                &mem_props,
                std::mem::size_of::<CompareUniforms>() as u64,
                vk::BufferUsageFlags::UNIFORM_BUFFER,
                false,
                true,
            )?
        });
        // Standard vendor-neutral staging buffer in HOST_VISIBLE system RAM for GPU DMA copy.
        init.staging_buf = Some(unsafe {
            HostBuffer::create(
                init.device.as_ref().expect("device"),
                &mem_props,
                32 * 1024 * 1024,
                vk::BufferUsageFlags::TRANSFER_SRC,
                false,
                false,
            )?
        });
        init.readback_buf = Some(unsafe {
            HostBuffer::create(
                init.device.as_ref().expect("device"),
                &mem_props,
                3840 * 2160 * 4,
                vk::BufferUsageFlags::TRANSFER_DST,
                true,
                false,
            )?
        });

        let mk_sampled = |dev: &ash::Device| unsafe {
            DeviceImage2D::create(
                dev,
                &mem_props,
                16,
                16,
                vk::Format::R8_UNORM,
                vk::ImageUsageFlags::SAMPLED | vk::ImageUsageFlags::TRANSFER_DST,
            )
        };
        for _ in 0..3 {
            let img = mk_sampled(init.device.as_ref().expect("device"))?;
            init.plane_bank_0.push(img);
        }
        for _ in 0..3 {
            let img = mk_sampled(init.device.as_ref().expect("device"))?;
            init.plane_bank_1.push(img);
        }
        for _ in 0..2 {
            let img = mk_sampled(init.device.as_ref().expect("device"))?;
            init.alpha_banks.push(img);
        }
        init.out_img = Some(unsafe {
            DeviceImage2D::create(
                init.device.as_ref().expect("device"),
                &mem_props,
                16,
                16,
                vk::Format::R8G8B8A8_UNORM,
                vk::ImageUsageFlags::STORAGE | vk::ImageUsageFlags::TRANSFER_SRC,
            )?
        });
        init.export_img = Some(unsafe {
            DeviceImage2D::create(
                init.device.as_ref().expect("device"),
                &mem_props,
                16,
                16,
                vk::Format::R8G8B8A8_UNORM,
                vk::ImageUsageFlags::STORAGE | vk::ImageUsageFlags::TRANSFER_SRC,
            )?
        });
        let slot_usage = vk::ImageUsageFlags::STORAGE
            | vk::ImageUsageFlags::SAMPLED
            | vk::ImageUsageFlags::TRANSFER_SRC
            | vk::ImageUsageFlags::TRANSFER_DST;
        init.slot_a_img = Some(unsafe {
            DeviceImage2D::create(
                init.device.as_ref().expect("device"),
                &mem_props,
                16,
                16,
                vk::Format::R16G16B16A16_SFLOAT,
                slot_usage,
            )?
        });
        init.slot_b_img = Some(unsafe {
            DeviceImage2D::create(
                init.device.as_ref().expect("device"),
                &mem_props,
                16,
                16,
                vk::Format::R16G16B16A16_SFLOAT,
                slot_usage,
            )?
        });

        // All fallible allocations succeeded; transfer ownership out of InitCleanup.
        let instance = init.instance.take().expect("instance");
        let device = init.device.take().expect("device");
        let command_pool = init.command_pool.take().expect("command_pool");
        let fence = init.fence.take().expect("fence");
        let query_pool = init.query_pool.take().expect("query_pool");
        let desc_set_layout = init.desc_set_layout.take().expect("desc_set_layout");
        let pipeline_layout = init.pipeline_layout.take().expect("pipeline_layout");
        let compare_desc_layout = init.compare_desc_layout.take().expect("compare_desc_layout");
        let compare_pipeline_layout = init.compare_pipeline_layout.take().expect("compare_pipeline_layout");
        let mut pipelines_drain = init.pipelines.drain(..);
        let pipeline = pipelines_drain.next().expect("pipeline");
        let pipeline_fp16 = pipelines_drain.next().expect("pipeline_fp16");
        let compare_pipeline = pipelines_drain.next().expect("compare_pipeline");
        drop(pipelines_drain);
        let desc_pool = init.desc_pool.take().expect("desc_pool");
        let uniform_buf = init.uniform_buf.take().expect("uniform_buf");
        let compare_uniform_buf = init.compare_uniform_buf.take().expect("compare_uniform_buf");
        let staging_buf = init.staging_buf.take().expect("staging_buf");
        let readback_buf = init.readback_buf.take().expect("readback_buf");
        let plane_banks: [[DeviceImage2D; 3]; 2] = [
            std::mem::take(&mut init.plane_bank_0)
                .try_into()
                .ok()
                .expect("3 planes bank 0"),
            std::mem::take(&mut init.plane_bank_1)
                .try_into()
                .ok()
                .expect("3 planes bank 1"),
        ];
        let alpha_banks: [DeviceImage2D; 2] = std::mem::take(&mut init.alpha_banks)
            .try_into()
            .ok()
            .expect("2 alpha banks");
        let out_img = init.out_img.take().expect("out_img");
        let export_img = init.export_img.take().expect("export_img");
        let slot_a_img = init.slot_a_img.take().expect("slot_a_img");
        let slot_b_img = init.slot_b_img.take().expect("slot_b_img");
        let bound_out_views = [out_img.view, out_img.view];

        #[cfg(windows)]
        let ext_allocator = if external_memory_supported
            && let Some(luid) = gpu_luid
            && ui_pid.is_some()
        {
            external_win32::Win32SharedAllocator::new(&instance, &device, luid).ok()
        } else {
            None
        };

        let mut this = Self {
            _entry: entry,
            instance,
            device,
            queue,
            command_pool,
            command_buffer,
            fence,
            query_pool,
            timestamp_supported,
            timestamp_period_ns,
            mem_props,
            desc_set_layout,
            pipeline_layout,
            pipeline,
            pipeline_fp16,
            compare_desc_layout,
            compare_pipeline_layout,
            compare_pipeline,
            desc_pool,
            desc_sets,
            compare_desc_set,
            uniform_buf,
            compare_uniform_buf,
            staging_buf,
            readback_buf,
            plane_banks,
            alpha_banks,
            out_img,
            export_img,
            slot_a_img,
            slot_b_img,
            pinned_img: None,
            pinned_valid: false,
            slot_a_key: None,
            slot_b_key: None,
            bound_out_views,
            bound_compare_views: (vk::ImageView::null(), vk::ImageView::null(), vk::ImageView::null()),
            #[cfg(windows)]
            ext_allocator,
            #[cfg(windows)]
            ext_surface: None,
            next_surface_id: 1,
            ui_pid,
            gpu_name,
            gpu_luid,
            external_memory_supported,
            validation_enabled,
            last_uploaded_keys: [None, None],
            last_out_is_external: false,
            last_out_dims: (0, 0),
        };
        this.update_descriptors(0, this.out_img.view);
        this.update_descriptors(1, this.out_img.view);
        Ok(this)
    }

    pub fn supports_zero_copy_surface(&self) -> bool {
        #[cfg(windows)]
        {
            self.ext_allocator.is_some()
        }
        #[cfg(not(windows))]
        {
            false
        }
    }

    /// Destroys the cached cross-process shared surface so the next render creates a fresh
    /// surface ID and duplicates a new Win32 handle into the UI process (e.g. after PreviewWindow reopen).
    pub fn reset_external_surface(&mut self) {
        #[cfg(windows)]
        if let Some(mut surf) = self.ext_surface.take() {
            unsafe {
                let _ = self.device.device_wait_idle();
                surf.destroy(&self.device);
            }
            self.bound_out_views = [vk::ImageView::null(); 2];
            self.bound_compare_views = (vk::ImageView::null(), vk::ImageView::null(), vk::ImageView::null());
            self.last_out_is_external = false;
            self.last_out_dims = (0, 0);
        }
    }

    fn update_descriptors(&mut self, bank: usize, out_view: vk::ImageView) {
        let u_info = vk::DescriptorBufferInfo::default()
            .buffer(self.uniform_buf.buffer)
            .range(vk::WHOLE_SIZE);
        let p_infos = [
            vk::DescriptorImageInfo::default()
                .image_view(self.plane_banks[bank][0].view)
                .image_layout(vk::ImageLayout::SHADER_READ_ONLY_OPTIMAL),
            vk::DescriptorImageInfo::default()
                .image_view(self.plane_banks[bank][1].view)
                .image_layout(vk::ImageLayout::SHADER_READ_ONLY_OPTIMAL),
            vk::DescriptorImageInfo::default()
                .image_view(self.plane_banks[bank][2].view)
                .image_layout(vk::ImageLayout::SHADER_READ_ONLY_OPTIMAL),
        ];
        let out_info = vk::DescriptorImageInfo::default()
            .image_view(out_view)
            .image_layout(vk::ImageLayout::GENERAL);
        let alpha_info = vk::DescriptorImageInfo::default()
            .image_view(self.alpha_banks[bank].view)
            .image_layout(vk::ImageLayout::SHADER_READ_ONLY_OPTIMAL);
        let ds = self.desc_sets[bank];

        let writes = [
            vk::WriteDescriptorSet::default()
                .dst_set(ds)
                .dst_binding(0)
                .descriptor_type(vk::DescriptorType::UNIFORM_BUFFER)
                .buffer_info(std::slice::from_ref(&u_info)),
            vk::WriteDescriptorSet::default()
                .dst_set(ds)
                .dst_binding(1)
                .descriptor_type(vk::DescriptorType::SAMPLED_IMAGE)
                .image_info(std::slice::from_ref(&p_infos[0])),
            vk::WriteDescriptorSet::default()
                .dst_set(ds)
                .dst_binding(2)
                .descriptor_type(vk::DescriptorType::SAMPLED_IMAGE)
                .image_info(std::slice::from_ref(&p_infos[1])),
            vk::WriteDescriptorSet::default()
                .dst_set(ds)
                .dst_binding(3)
                .descriptor_type(vk::DescriptorType::SAMPLED_IMAGE)
                .image_info(std::slice::from_ref(&p_infos[2])),
            vk::WriteDescriptorSet::default()
                .dst_set(ds)
                .dst_binding(4)
                .descriptor_type(vk::DescriptorType::STORAGE_IMAGE)
                .image_info(std::slice::from_ref(&out_info)),
            vk::WriteDescriptorSet::default()
                .dst_set(ds)
                .dst_binding(5)
                .descriptor_type(vk::DescriptorType::SAMPLED_IMAGE)
                .image_info(std::slice::from_ref(&alpha_info)),
        ];
        unsafe { self.device.update_descriptor_sets(&writes, &[]) };
        self.bound_out_views[bank] = out_view;
    }

    #[allow(clippy::too_many_arguments)]
    fn ensure_resources(
        &mut self,
        bank: usize,
        plane_dims: [(u32, u32); 3],
        plane_fmt: vk::Format,
        alpha_spec: Option<((u32, u32), vk::Format)>,
        out_dims: (u32, u32),
        staging_needed: u64,
        need_readback: bool,
        use_external: bool,
        fp16_target: Fp16Target,
    ) -> Result<bool, GpuError> {
        let (out_w, out_h) = out_dims;
        let mut desc_dirty = false;

        if staging_needed > self.staging_buf.size {
            let alloc_size = checked_next_pow2_u64(staging_needed)?;
            let next = unsafe {
                HostBuffer::create(
                    &self.device,
                    &self.mem_props,
                    alloc_size,
                    vk::BufferUsageFlags::TRANSFER_SRC,
                    false,
                    false,
                )?
            };
            unsafe { self.staging_buf.destroy(&self.device) };
            self.staging_buf = next;
        }

        if need_readback {
            let rb_need = checked_rgba8_byte_len_u64(out_w, out_h)?;
            if rb_need > self.readback_buf.size {
                let alloc_size = checked_next_pow2_u64(rb_need)?;
                let next = unsafe {
                    HostBuffer::create(
                        &self.device,
                        &self.mem_props,
                        alloc_size,
                        vk::BufferUsageFlags::TRANSFER_DST,
                        true,
                        false,
                    )?
                };
                unsafe { self.readback_buf.destroy(&self.device) };
                self.readback_buf = next;
            }
        }

        for (i, &(w, h)) in plane_dims.iter().enumerate() {
            if !self.plane_banks[bank][i].matches(w, h, plane_fmt) {
                let next = unsafe {
                    DeviceImage2D::create(
                        &self.device,
                        &self.mem_props,
                        w,
                        h,
                        plane_fmt,
                        vk::ImageUsageFlags::SAMPLED | vk::ImageUsageFlags::TRANSFER_DST,
                    )?
                };
                unsafe { self.plane_banks[bank][i].destroy(&self.device) };
                self.plane_banks[bank][i] = next;
                desc_dirty = true;
                self.last_uploaded_keys[bank] = None;
            }
        }

        if let Some(((aw, ah), afmt)) = alpha_spec
            && !self.alpha_banks[bank].matches(aw, ah, afmt)
        {
            let next = unsafe {
                DeviceImage2D::create(
                    &self.device,
                    &self.mem_props,
                    aw,
                    ah,
                    afmt,
                    vk::ImageUsageFlags::SAMPLED | vk::ImageUsageFlags::TRANSFER_DST,
                )?
            };
            unsafe { self.alpha_banks[bank].destroy(&self.device) };
            self.alpha_banks[bank] = next;
            desc_dirty = true;
            self.last_uploaded_keys[bank] = None;
        }

        #[allow(unused_mut)]
        let mut using_external = false;
        #[cfg(windows)]
        if use_external
            && fp16_target == Fp16Target::None
            && let Some(alloc) = &self.ext_allocator
            && let Some(pid) = self.ui_pid
        {
            let need_new = self
                .ext_surface
                .as_ref()
                .is_none_or(|s| s.width != out_w || s.height != out_h);
            if need_new {
                let id = self.next_surface_id;
                let next = alloc.create_surface(
                    &self.device,
                    &self.mem_props,
                    id,
                    out_w,
                    out_h,
                    pid,
                )?;
                self.next_surface_id += 1;
                if let Some(mut old) = self.ext_surface.replace(next) {
                    unsafe { old.destroy(&self.device) };
                }
                self.bound_out_views = [vk::ImageView::null(); 2];
                self.bound_compare_views = (vk::ImageView::null(), vk::ImageView::null(), vk::ImageView::null());
                self.last_out_dims = (0, 0);
                desc_dirty = true;
            }
            using_external = true;
        }
        #[cfg(not(windows))]
        let _ = (use_external, self.ui_pid, self.next_surface_id);

        let target_view = if using_external {
            #[cfg(windows)]
            {
                self.ext_surface.as_ref().expect("created surface").view
            }
            #[cfg(not(windows))]
            {
                unreachable!()
            }
        } else {
            match fp16_target {
                Fp16Target::SlotA => {
                    if !self.slot_a_img.matches(out_w, out_h, vk::Format::R16G16B16A16_SFLOAT) {
                        ensure_slot_image(&self.device, &self.mem_props, &mut self.slot_a_img, out_w, out_h)?;
                        self.bound_out_views = [vk::ImageView::null(); 2];
                        self.bound_compare_views = (vk::ImageView::null(), vk::ImageView::null(), vk::ImageView::null());
                        desc_dirty = true;
                    }
                    self.slot_a_img.view
                }
                Fp16Target::SlotB => {
                    if !self.slot_b_img.matches(out_w, out_h, vk::Format::R16G16B16A16_SFLOAT) {
                        ensure_slot_image(&self.device, &self.mem_props, &mut self.slot_b_img, out_w, out_h)?;
                        self.bound_out_views = [vk::ImageView::null(); 2];
                        self.bound_compare_views = (vk::ImageView::null(), vk::ImageView::null(), vk::ImageView::null());
                        desc_dirty = true;
                    }
                    self.slot_b_img.view
                }
                Fp16Target::Pinned => {
                    let need_alloc = self
                        .pinned_img
                        .as_ref()
                        .is_none_or(|img| !img.matches(out_w, out_h, vk::Format::R16G16B16A16_SFLOAT));
                    if need_alloc {
                        let usage = vk::ImageUsageFlags::STORAGE
                            | vk::ImageUsageFlags::SAMPLED
                            | vk::ImageUsageFlags::TRANSFER_SRC
                            | vk::ImageUsageFlags::TRANSFER_DST;
                        let next = unsafe {
                            DeviceImage2D::create(
                                &self.device,
                                &self.mem_props,
                                out_w,
                                out_h,
                                vk::Format::R16G16B16A16_SFLOAT,
                                usage,
                            )?
                        };
                        if let Some(mut old) = self.pinned_img.replace(next) {
                            unsafe { old.destroy(&self.device) };
                        }
                        self.pinned_valid = false;
                        self.bound_out_views = [vk::ImageView::null(); 2];
                        self.bound_compare_views = (vk::ImageView::null(), vk::ImageView::null(), vk::ImageView::null());
                        desc_dirty = true;
                    }
                    self.pinned_img.as_ref().expect("pinned image").view
                }
                Fp16Target::None => {
                    if !self.out_img.matches(out_w, out_h, vk::Format::R8G8B8A8_UNORM) {
                        let next = unsafe {
                            DeviceImage2D::create(
                                &self.device,
                                &self.mem_props,
                                out_w,
                                out_h,
                                vk::Format::R8G8B8A8_UNORM,
                                vk::ImageUsageFlags::STORAGE | vk::ImageUsageFlags::TRANSFER_SRC,
                            )?
                        };
                        unsafe { self.out_img.destroy(&self.device) };
                        self.out_img = next;
                        self.bound_out_views = [vk::ImageView::null(); 2];
                        self.bound_compare_views = (vk::ImageView::null(), vk::ImageView::null(), vk::ImageView::null());
                        self.last_out_dims = (0, 0);
                        desc_dirty = true;
                    }
                    self.out_img.view
                }
            }
        };

        if desc_dirty || self.bound_out_views[bank] != target_view {
            self.update_descriptors(bank, target_view);
        }
        Ok(using_external)
    }

    pub fn render_frame(
        &mut self,
        frame: &VsFrameRef,
        cache_key: Option<(u64, u32, u32)>,
        color: &FrameColorProps,
        view: &RenderViewParams,
        use_external_surface: bool,
        need_readback: bool,
    ) -> Result<GpuRenderTimings, GpuError> {
        self.render_frame_with_alpha(
            frame,
            None,
            cache_key,
            color,
            view,
            use_external_surface,
            need_readback,
        )
    }

    #[allow(clippy::too_many_arguments)]
    pub fn render_frame_with_alpha(
        &mut self,
        frame: &VsFrameRef,
        alpha_frame: Option<&VsFrameRef>,
        cache_key: Option<(u64, u32, u32)>,
        color: &FrameColorProps,
        view: &RenderViewParams,
        use_external_surface: bool,
        need_readback: bool,
    ) -> Result<GpuRenderTimings, GpuError> {
        self.render_frame_internal(
            frame,
            alpha_frame,
            cache_key,
            color,
            view,
            use_external_surface,
            need_readback,
            0,
            Fp16Target::None,
        )
    }

    #[allow(clippy::too_many_arguments)]
    fn render_frame_internal(
        &mut self,
        frame: &VsFrameRef,
        alpha_frame: Option<&VsFrameRef>,
        cache_key: Option<(u64, u32, u32)>,
        color: &FrameColorProps,
        view: &RenderViewParams,
        use_external_surface: bool,
        need_readback: bool,
        bank: usize,
        fp16_target: Fp16Target,
    ) -> Result<GpuRenderTimings, GpuError> {
        let t_total0 = Instant::now();
        let fmt = frame.format();
        let width = frame.width(0);
        let height = frame.height(0);
        if width == 0 || height == 0 {
            return Err(GpuError::ExternalSurface(format!(
                "Invalid frame dimensions: {width}x{height}"
            )));
        }
        let num_planes = fmt.numPlanes.clamp(1, 3) as usize;
        let bps = fmt.bytesPerSample.max(1) as usize;

        let (plane_fmt, raw_scale) = plane_vk_format(fmt.sampleType, bps)?;
        let plane_dims = [
            (width, height),
            if num_planes > 1 {
                (frame.width(1), frame.height(1))
            } else {
                (1, 1)
            },
            if num_planes > 2 {
                (frame.width(2), frame.height(2))
            } else {
                (1, 1)
            },
        ];

        let mut staging_offsets = [0u64; 3];
        let mut plane_row_texels = [0u32; 3];
        let mut plane_slices: [Option<&[u8]>; 3] = [None; 3];
        let mut total_staging = 0u64;
        for p in 0..num_planes {
            let (pw, ph) = plane_dims[p];
            let stride = frame.stride(p);
            let bytes = frame.plane_bytes(p).ok_or_else(|| {
                GpuError::ExternalSurface(format!("Frame plane {p} data pointer is null"))
            })?;
            let (row_texels, plane_len) =
                validate_plane_layout(p, pw, ph, stride, bps, bytes.len())?;
            // Align each plane offset to 16 bytes for optimal DMA across NVIDIA/AMD/Intel.
            total_staging = total_staging
                .checked_add(15)
                .map(|v| v & !15)
                .ok_or_else(|| GpuError::ExternalSurface("Staging offset overflow".into()))?;
            staging_offsets[p] = total_staging;
            plane_row_texels[p] = row_texels;
            plane_slices[p] = Some(&bytes[..plane_len]);
            total_staging = total_staging
                .checked_add(plane_len as u64)
                .ok_or_else(|| GpuError::ExternalSurface("Staging size overflow".into()))?;
        }

        let active_alpha_mode = if alpha_frame.is_some() {
            match view.alpha_mode {
                AlphaMode::None => 0u32,
                AlphaMode::Checkerboard => 1u32,
                AlphaMode::MaskTint => 2u32,
                AlphaMode::AlphaPlane => 3u32,
            }
        } else {
            0u32
        };

        let mut alpha_staging_off = 0u64;
        let mut alpha_row_texels = 0u32;
        let mut alpha_slice: Option<&[u8]> = None;
        let mut alpha_raw_scale = 255.0f32;
        let mut alpha_max_int = 255.0f32;
        let mut alpha_sample_type = 0u32;
        let mut alpha_spec: Option<((u32, u32), vk::Format)> = None;
        if let Some(af) = alpha_frame
            && (active_alpha_mode != 0 || view.plane_mode == PlaneViewMode::SplitPlanes)
        {
            let afmt = af.format();
            let alpha_bps = afmt.bytesPerSample.max(1) as usize;
            let (avk, ascale) = plane_vk_format(afmt.sampleType, alpha_bps)?;
            alpha_raw_scale = ascale;
            alpha_sample_type = afmt.sampleType as u32;
            alpha_max_int = ((1u64 << afmt.bitsPerSample.clamp(8, 16)) - 1) as f32;
            let aw = af.width(0);
            let ah = af.height(0);
            let astride = af.stride(0);
            let abytes = af.plane_bytes(0).ok_or_else(|| {
                GpuError::ExternalSurface("Alpha plane data pointer is null".into())
            })?;
            let (arow_texels, alen) =
                validate_plane_layout(0, aw, ah, astride, alpha_bps, abytes.len())?;
            alpha_spec = Some(((aw, ah), avk));
            total_staging = total_staging
                .checked_add(15)
                .map(|v| v & !15)
                .ok_or_else(|| GpuError::ExternalSurface("Alpha staging offset overflow".into()))?;
            alpha_staging_off = total_staging;
            alpha_row_texels = arow_texels;
            alpha_slice = Some(&abytes[..alen]);
            total_staging = total_staging
                .checked_add(alen as u64)
                .ok_or_else(|| GpuError::ExternalSurface("Alpha staging size overflow".into()))?;
        }

        let using_external = self.ensure_resources(
            bank,
            plane_dims,
            plane_fmt,
            alpha_spec,
            (width, height),
            total_staging.max(256),
            need_readback,
            use_external_surface,
            fp16_target,
        )?;

        let has_alpha_upload = alpha_spec.is_some();
        let upload_tag = (u8::from(view.plane_mode == PlaneViewMode::Alpha) << 1)
            | u8::from(has_alpha_upload);
        let full_key = cache_key.map(|(g, o, f)| (g, o, f, upload_tag));
        let need_upload = full_key.is_none() || full_key != self.last_uploaded_keys[bank];

        let t_up0 = Instant::now();
        if need_upload {
            for (p, &off) in staging_offsets.iter().take(num_planes).enumerate() {
                let bytes = plane_slices[p].expect("validated plane slice");
                unsafe {
                    std::ptr::copy_nonoverlapping(
                        bytes.as_ptr(),
                        self.staging_buf.mapped.add(off as usize),
                        bytes.len(),
                    );
                }
            }
            if let Some(abytes) = alpha_slice {
                unsafe {
                    std::ptr::copy_nonoverlapping(
                        abytes.as_ptr(),
                        self.staging_buf.mapped.add(alpha_staging_off as usize),
                        abytes.len(),
                    );
                }
            }
        }
        let upload_ms = t_up0.elapsed().as_secs_f64() * 1000.0;

        let is_rgb = fmt.colorFamily == vsscope_vs_sys::ffi::CF_RGB;
        let uniforms = RenderUniforms {
            width,
            height,
            chroma_w: plane_dims[1].0,
            chroma_h: plane_dims[1].1,
            color_family: fmt.colorFamily as u32,
            bits_per_sample: fmt.bitsPerSample as u32,
            sample_type: fmt.sampleType as u32,
            subsampling_w: fmt.subSamplingW as u32,
            subsampling_h: fmt.subSamplingH as u32,
            matrix: color.effective_matrix(width, height, is_rgb),
            full_range: u32::from(color.effective_full_range(is_rgb)),
            transfer: color.transfer.unwrap_or(1),
            chroma_location: color.effective_chroma_location(width, height),
            chroma_kernel: match view.chroma_kernel {
                ChromaKernel::Point => 0,
                ChromaKernel::Bilinear => 1,
                ChromaKernel::Bicubic => 2,
                ChromaKernel::Spline36 => 3,
            },
            tone_map_mode: match view.tone_map_mode {
                ToneMapMode::Passthrough => 0,
                ToneMapMode::Bt2390 => 1,
                ToneMapMode::Mobius => 2,
                ToneMapMode::Reinhard => 3,
                ToneMapMode::Clip => 4,
                ToneMapMode::NitHeatmap => 5,
            },
            plane_mode: match view.plane_mode {
                PlaneViewMode::Color => 0,
                PlaneViewMode::Plane0 => 1,
                PlaneViewMode::Plane1 => 2,
                PlaneViewMode::Plane2 => 3,
                PlaneViewMode::Alpha => 4,
                PlaneViewMode::SplitPlanes => 5,
            },
            display_filter: match view.display_filter {
                DisplayFilter::None => 0,
                DisplayFilter::ShadowBoost => 1,
                DisplayFilter::Solar => 2,
                DisplayFilter::EdgeHighlight => 3,
                DisplayFilter::LegalRangeAlert => 4,
            },
            dither_mode: if fp16_target != Fp16Target::None {
                0
            } else {
                match view.dither_mode {
                    DitherMode::None => 0,
                    DitherMode::Ordered => 1,
                }
            },
            separate_fields: u32::from(view.separate_fields),
            alpha_mode: active_alpha_mode,
            raw_scale,
            target_peak_nits: view.target_peak_nits,
            source_peak_nits: color
                .max_cll
                .filter(|&v| v.is_finite() && v > 1.0)
                .or_else(|| color.mastering_max_luminance.filter(|&v| v.is_finite() && v > 1.0))
                .unwrap_or(1000.0),
            subpixel_x: view.subpixel_offset_x,
            subpixel_y: view.subpixel_offset_y,
            alpha_raw_scale,
            alpha_max_int,
            alpha_sample_type,
            filter_gain: view.filter_gain.clamp(1.0, 8.0),
            primaries: color.effective_primaries(width, height),
            field_based: color.field_based.unwrap_or(0),
            has_alpha_tex: u32::from(has_alpha_upload),
        };
        let u_bytes = bytemuck::bytes_of(&uniforms);
        unsafe {
            std::ptr::copy_nonoverlapping(u_bytes.as_ptr(), self.uniform_buf.mapped, u_bytes.len());
        }

        let t_disp0 = Instant::now();
        unsafe {
            self.device.reset_fences(&[self.fence])?;
            self.device
                .reset_command_buffer(self.command_buffer, vk::CommandBufferResetFlags::empty())?;
            self.device.begin_command_buffer(
                self.command_buffer,
                &vk::CommandBufferBeginInfo::default()
                    .flags(vk::CommandBufferUsageFlags::ONE_TIME_SUBMIT),
            )?;
            if self.timestamp_supported {
                self.device
                    .cmd_reset_query_pool(self.command_buffer, self.query_pool, 0, 2);
            }

            // Transition plane images & DMA copy from staging buffer when frame changed.
            if need_upload {
                let mut to_dst = Vec::with_capacity(num_planes + 1);
                for img in self.plane_banks[bank].iter().take(num_planes) {
                    to_dst.push(image_barrier(
                        img.image,
                        vk::ImageLayout::UNDEFINED,
                        vk::ImageLayout::TRANSFER_DST_OPTIMAL,
                        vk::AccessFlags::empty(),
                        vk::AccessFlags::TRANSFER_WRITE,
                    ));
                }
                if has_alpha_upload {
                    to_dst.push(image_barrier(
                        self.alpha_banks[bank].image,
                        vk::ImageLayout::UNDEFINED,
                        vk::ImageLayout::TRANSFER_DST_OPTIMAL,
                        vk::AccessFlags::empty(),
                        vk::AccessFlags::TRANSFER_WRITE,
                    ));
                }
                self.device.cmd_pipeline_barrier(
                    self.command_buffer,
                    vk::PipelineStageFlags::TOP_OF_PIPE,
                    vk::PipelineStageFlags::TRANSFER,
                    vk::DependencyFlags::empty(),
                    &[],
                    &[],
                    &to_dst,
                );

                for (p, &off) in staging_offsets.iter().take(num_planes).enumerate() {
                    let region = vk::BufferImageCopy::default()
                        .buffer_offset(off)
                        .buffer_row_length(plane_row_texels[p])
                        .buffer_image_height(plane_dims[p].1)
                        .image_subresource(vk::ImageSubresourceLayers {
                            aspect_mask: vk::ImageAspectFlags::COLOR,
                            mip_level: 0,
                            base_array_layer: 0,
                            layer_count: 1,
                        })
                        .image_extent(vk::Extent3D {
                            width: plane_dims[p].0,
                            height: plane_dims[p].1,
                            depth: 1,
                        });
                    self.device.cmd_copy_buffer_to_image(
                        self.command_buffer,
                        self.staging_buf.buffer,
                        self.plane_banks[bank][p].image,
                        vk::ImageLayout::TRANSFER_DST_OPTIMAL,
                        &[region],
                    );
                }

                if let Some(((aw, ah), _)) = alpha_spec {
                    let region = vk::BufferImageCopy::default()
                        .buffer_offset(alpha_staging_off)
                        .buffer_row_length(alpha_row_texels)
                        .buffer_image_height(ah)
                        .image_subresource(vk::ImageSubresourceLayers {
                            aspect_mask: vk::ImageAspectFlags::COLOR,
                            mip_level: 0,
                            base_array_layer: 0,
                            layer_count: 1,
                        })
                        .image_extent(vk::Extent3D {
                            width: aw,
                            height: ah,
                            depth: 1,
                        });
                    self.device.cmd_copy_buffer_to_image(
                        self.command_buffer,
                        self.staging_buf.buffer,
                        self.alpha_banks[bank].image,
                        vk::ImageLayout::TRANSFER_DST_OPTIMAL,
                        &[region],
                    );
                }

                let mut to_read = Vec::with_capacity(4);
                for (p, img) in self.plane_banks[bank].iter().enumerate() {
                    let old = if p < num_planes {
                        vk::ImageLayout::TRANSFER_DST_OPTIMAL
                    } else if img.layout == vk::ImageLayout::SHADER_READ_ONLY_OPTIMAL {
                        continue;
                    } else {
                        vk::ImageLayout::UNDEFINED
                    };
                    to_read.push(image_barrier(
                        img.image,
                        old,
                        vk::ImageLayout::SHADER_READ_ONLY_OPTIMAL,
                        if p < num_planes {
                            vk::AccessFlags::TRANSFER_WRITE
                        } else {
                            vk::AccessFlags::empty()
                        },
                        vk::AccessFlags::SHADER_READ,
                    ));
                }
                if has_alpha_upload || self.alpha_banks[bank].layout != vk::ImageLayout::SHADER_READ_ONLY_OPTIMAL {
                    to_read.push(image_barrier(
                        self.alpha_banks[bank].image,
                        if has_alpha_upload {
                            vk::ImageLayout::TRANSFER_DST_OPTIMAL
                        } else {
                            vk::ImageLayout::UNDEFINED
                        },
                        vk::ImageLayout::SHADER_READ_ONLY_OPTIMAL,
                        if has_alpha_upload {
                            vk::AccessFlags::TRANSFER_WRITE
                        } else {
                            vk::AccessFlags::empty()
                        },
                        vk::AccessFlags::SHADER_READ,
                    ));
                }
                if !to_read.is_empty() {
                    self.device.cmd_pipeline_barrier(
                        self.command_buffer,
                        vk::PipelineStageFlags::TRANSFER,
                        vk::PipelineStageFlags::COMPUTE_SHADER,
                        vk::DependencyFlags::empty(),
                        &[],
                        &[],
                        &to_read,
                    );
                }
            } else if self.alpha_banks[bank].layout != vk::ImageLayout::SHADER_READ_ONLY_OPTIMAL {
                let b = image_barrier(
                    self.alpha_banks[bank].image,
                    vk::ImageLayout::UNDEFINED,
                    vk::ImageLayout::SHADER_READ_ONLY_OPTIMAL,
                    vk::AccessFlags::empty(),
                    vk::AccessFlags::SHADER_READ,
                );
                self.device.cmd_pipeline_barrier(
                    self.command_buffer,
                    vk::PipelineStageFlags::TOP_OF_PIPE,
                    vk::PipelineStageFlags::COMPUTE_SHADER,
                    vk::DependencyFlags::empty(),
                    &[],
                    &[],
                    &[b],
                );
            }

            // Transition output image into GENERAL for storage write.
            let (out_vk_img, out_old_layout) = if using_external {
                #[cfg(windows)]
                {
                    let surf = self.ext_surface.as_ref().expect("external surface");
                    let old = if surf.initialized {
                        vk::ImageLayout::GENERAL
                    } else {
                        vk::ImageLayout::UNDEFINED
                    };
                    (surf.image, old)
                }
                #[cfg(not(windows))]
                {
                    unreachable!()
                }
            } else {
                match fp16_target {
                    Fp16Target::SlotA => (self.slot_a_img.image, self.slot_a_img.layout),
                    Fp16Target::SlotB => (self.slot_b_img.image, self.slot_b_img.layout),
                    Fp16Target::Pinned => {
                        let p = self.pinned_img.as_ref().expect("pinned image");
                        (p.image, p.layout)
                    }
                    Fp16Target::None => (self.out_img.image, self.out_img.layout),
                }
            };

            let out_to_general = image_barrier(
                out_vk_img,
                out_old_layout,
                vk::ImageLayout::GENERAL,
                vk::AccessFlags::empty(),
                vk::AccessFlags::SHADER_WRITE,
            );
            self.device.cmd_pipeline_barrier(
                self.command_buffer,
                vk::PipelineStageFlags::TOP_OF_PIPE,
                vk::PipelineStageFlags::COMPUTE_SHADER,
                vk::DependencyFlags::empty(),
                &[],
                &[],
                &[out_to_general],
            );

            self.device.cmd_bind_pipeline(
                self.command_buffer,
                vk::PipelineBindPoint::COMPUTE,
                if fp16_target != Fp16Target::None { self.pipeline_fp16 } else { self.pipeline },
            );
            self.device.cmd_bind_descriptor_sets(
                self.command_buffer,
                vk::PipelineBindPoint::COMPUTE,
                self.pipeline_layout,
                0,
                &[self.desc_sets[bank]],
                &[],
            );
            if self.timestamp_supported {
                self.device.cmd_write_timestamp(
                    self.command_buffer,
                    vk::PipelineStageFlags::COMPUTE_SHADER,
                    self.query_pool,
                    0,
                );
            }
            self.device.cmd_dispatch(
                self.command_buffer,
                width.div_ceil(16),
                height.div_ceil(16),
                1,
            );
            if self.timestamp_supported {
                self.device.cmd_write_timestamp(
                    self.command_buffer,
                    vk::PipelineStageFlags::COMPUTE_SHADER,
                    self.query_pool,
                    1,
                );
            }

            if need_readback {
                let to_src = image_barrier(
                    out_vk_img,
                    vk::ImageLayout::GENERAL,
                    vk::ImageLayout::TRANSFER_SRC_OPTIMAL,
                    vk::AccessFlags::SHADER_WRITE,
                    vk::AccessFlags::TRANSFER_READ,
                );
                self.device.cmd_pipeline_barrier(
                    self.command_buffer,
                    vk::PipelineStageFlags::COMPUTE_SHADER,
                    vk::PipelineStageFlags::TRANSFER,
                    vk::DependencyFlags::empty(),
                    &[],
                    &[],
                    &[to_src],
                );
                let copy = vk::BufferImageCopy::default()
                    .image_subresource(vk::ImageSubresourceLayers {
                        aspect_mask: vk::ImageAspectFlags::COLOR,
                        mip_level: 0,
                        base_array_layer: 0,
                        layer_count: 1,
                    })
                    .image_extent(vk::Extent3D {
                        width,
                        height,
                        depth: 1,
                    });
                self.device.cmd_copy_image_to_buffer(
                    self.command_buffer,
                    out_vk_img,
                    vk::ImageLayout::TRANSFER_SRC_OPTIMAL,
                    self.readback_buf.buffer,
                    &[copy],
                );
                if using_external {
                    let back = image_barrier(
                        out_vk_img,
                        vk::ImageLayout::TRANSFER_SRC_OPTIMAL,
                        vk::ImageLayout::GENERAL,
                        vk::AccessFlags::TRANSFER_READ,
                        vk::AccessFlags::empty(),
                    );
                    self.device.cmd_pipeline_barrier(
                        self.command_buffer,
                        vk::PipelineStageFlags::TRANSFER,
                        vk::PipelineStageFlags::BOTTOM_OF_PIPE,
                        vk::DependencyFlags::empty(),
                        &[],
                        &[],
                        &[back],
                    );
                }
            } else if fp16_target != Fp16Target::None {
                // Directly transition FP16 compare/pinned target to SHADER_READ_ONLY_OPTIMAL in the same submit (0 copy, 0 extra fence).
                let to_sampled = image_barrier(
                    out_vk_img,
                    vk::ImageLayout::GENERAL,
                    vk::ImageLayout::SHADER_READ_ONLY_OPTIMAL,
                    vk::AccessFlags::SHADER_WRITE,
                    vk::AccessFlags::SHADER_READ,
                );
                self.device.cmd_pipeline_barrier(
                    self.command_buffer,
                    vk::PipelineStageFlags::COMPUTE_SHADER,
                    vk::PipelineStageFlags::COMPUTE_SHADER,
                    vk::DependencyFlags::empty(),
                    &[],
                    &[],
                    &[to_sampled],
                );
            } else if using_external {
                // Flush shader writes before KeyedMutex release for cross-API visibility on NVIDIA/AMD/Intel.
                // Vulkan forbids non-zero dstAccessMask with BOTTOM_OF_PIPE; ALL_COMMANDS is spec-valid.
                let flush = image_barrier(
                    out_vk_img,
                    vk::ImageLayout::GENERAL,
                    vk::ImageLayout::GENERAL,
                    vk::AccessFlags::SHADER_WRITE,
                    vk::AccessFlags::MEMORY_READ,
                );
                self.device.cmd_pipeline_barrier(
                    self.command_buffer,
                    vk::PipelineStageFlags::COMPUTE_SHADER,
                    vk::PipelineStageFlags::ALL_COMMANDS,
                    vk::DependencyFlags::empty(),
                    &[],
                    &[],
                    &[flush],
                );
            }

            self.device.end_command_buffer(self.command_buffer)?;

            let submit_res = (|| -> Result<(), vk::Result> {
                #[cfg(windows)]
                if using_external {
                    let surf = self.ext_surface.as_ref().expect("external surface");
                    let syncs = [surf.memory];
                    let keys = [0u64];
                    // Finite 5 s timeout avoids permanent deadlock / GPU TDR if UI fails to release key 0.
                    let timeouts = [5_000u32];
                    let mut km = vk::Win32KeyedMutexAcquireReleaseInfoKHR::default()
                        .acquire_syncs(&syncs)
                        .acquire_keys(&keys)
                        .acquire_timeouts(&timeouts)
                        .release_syncs(&syncs)
                        .release_keys(&keys);
                    let submit = vk::SubmitInfo::default()
                        .push_next(&mut km)
                        .command_buffers(std::slice::from_ref(&self.command_buffer));
                    self.device.queue_submit(self.queue, &[submit], self.fence)?;
                } else {
                    let submit = vk::SubmitInfo::default()
                        .command_buffers(std::slice::from_ref(&self.command_buffer));
                    self.device.queue_submit(self.queue, &[submit], self.fence)?;
                }

                #[cfg(not(windows))]
                {
                    let submit = vk::SubmitInfo::default()
                        .command_buffers(std::slice::from_ref(&self.command_buffer));
                    self.device.queue_submit(self.queue, &[submit], self.fence)?;
                }

                self.device.wait_for_fences(&[self.fence], true, u64::MAX)
            })();

            if let Err(err) = submit_res {
                if need_upload {
                    self.last_uploaded_keys[bank] = None;
                }
                return Err(err.into());
            }
        }
        // Commit tracked Vulkan image layouts only after fence completion.
        if need_upload {
            for img in &mut self.plane_banks[bank] {
                img.layout = vk::ImageLayout::SHADER_READ_ONLY_OPTIMAL;
            }
            self.last_uploaded_keys[bank] = full_key;
        }
        self.alpha_banks[bank].layout = vk::ImageLayout::SHADER_READ_ONLY_OPTIMAL;
        if using_external {
            #[cfg(windows)]
            if let Some(surf) = self.ext_surface.as_mut() {
                surf.initialized = true;
            }
        } else {
            match fp16_target {
                Fp16Target::SlotA => self.slot_a_img.layout = vk::ImageLayout::SHADER_READ_ONLY_OPTIMAL,
                Fp16Target::SlotB => self.slot_b_img.layout = vk::ImageLayout::SHADER_READ_ONLY_OPTIMAL,
                Fp16Target::Pinned => {
                    if let Some(p) = self.pinned_img.as_mut() {
                        p.layout = vk::ImageLayout::SHADER_READ_ONLY_OPTIMAL;
                    }
                }
                Fp16Target::None => {
                    self.out_img.layout = if need_readback {
                        vk::ImageLayout::TRANSFER_SRC_OPTIMAL
                    } else {
                        vk::ImageLayout::GENERAL
                    };
                }
            }
        }
        let dispatch_ms = t_disp0.elapsed().as_secs_f64() * 1000.0;

        let mut timestamps = [0u64; 2];
        let gpu_kernel_ms = unsafe {
            if self.timestamp_supported
                && self
                    .device
                    .get_query_pool_results(
                        self.query_pool,
                        0,
                        &mut timestamps,
                        vk::QueryResultFlags::TYPE_64,
                    )
                    .is_ok()
                && timestamps[1] >= timestamps[0]
            {
                ((timestamps[1] - timestamps[0]) as f64)
                    * (self.timestamp_period_ns as f64)
                    / 1_000_000.0
            } else {
                dispatch_ms
            }
        };

        let external_surface = if using_external {
            #[cfg(windows)]
            {
                if let Some(s) = self.ext_surface.as_mut() {
                    let handle = s.ensure_ui_handle()?;
                    Some(SharedSurfaceInfo {
                        surface_id: s.surface_id,
                        handle,
                        width: s.width,
                        height: s.height,
                        keyed_mutex: true,
                    })
                } else {
                    None
                }
            }
            #[cfg(not(windows))]
            {
                None
            }
        } else {
            None
        };

        if fp16_target == Fp16Target::None {
            self.last_out_is_external = using_external;
            self.last_out_dims = (width, height);
        }

        Ok(GpuRenderTimings {
            upload_ms,
            dispatch_ms,
            gpu_kernel_ms,
            total_ms: t_total0.elapsed().as_secs_f64() * 1000.0,
            external_surface,
        })
    }

    pub fn output_rgba_slice(&self, width: u32, height: u32) -> &[u8] {
        let len = (width as usize)
            .checked_mul(height as usize)
            .and_then(|px| px.checked_mul(4))
            .expect("readback slice size overflow");
        assert!(len <= self.readback_buf.size as usize, "readback slice exceeds buffer");
        unsafe { std::slice::from_raw_parts(self.readback_buf.mapped, len) }
    }

    /// Renders a single frame through the full GPU WYSIWYG pipeline (HDR ToneMap, subpixel shift,
    /// separate fields, display filter, alpha) into a dedicated scratch image for PNG export
    /// without disturbing active Zero-Copy OR SHM preview state.
    pub fn render_frame_export_rgba(
        &mut self,
        frame: &VsFrameRef,
        alpha_frame: Option<&VsFrameRef>,
        color: &FrameColorProps,
        view: &RenderViewParams,
    ) -> Result<(u32, u32, Vec<u8>), GpuError> {
        let prev_ext = self.last_out_is_external;
        let prev_dims = self.last_out_dims;
        let w = frame.width(0);
        let h = frame.height(0);
        std::mem::swap(&mut self.out_img, &mut self.export_img);
        // Use Bank 1 for export so Bank 0's cached preview plane textures remain intact.
        let res = self.render_frame_internal(frame, alpha_frame, None, color, view, false, true, 1, Fp16Target::None);
        std::mem::swap(&mut self.out_img, &mut self.export_img);
        self.last_out_is_external = prev_ext;
        self.last_out_dims = prev_dims;
        res?;
        Ok((w, h, self.output_rgba_slice(w, h).to_vec()))
    }

    pub fn has_pinned_snapshot(&self) -> bool {
        self.pinned_valid && self.pinned_img.is_some()
    }

    /// Reads a small clamped RGBA8 patch directly from the already-rendered GPU output image
    /// for Loupe magnification (works identically for Zero-Copy GPU and SHM modes).
    pub fn read_output_patch(
        &mut self,
        cx: u32,
        cy: u32,
        radius: u32,
    ) -> Result<(u32, u32, Vec<u8>), GpuError> {
        let (out_w, out_h) = self.last_out_dims;
        if out_w == 0 || out_h == 0 {
            return Err(GpuError::ExternalSurface("No frame rendered yet".into()));
        }
        let bounds = compute_patch_bounds(cx, cy, radius, out_w, out_h);
        let PatchBounds {
            cx: clamped_cx,
            cy: clamped_cy,
            r,
            side,
            x0,
            y0,
            copy_w,
            copy_h,
        } = bounds;

        let using_ext = self.last_out_is_external;
        let (src_img, old_layout) = if using_ext {
            #[cfg(windows)]
            {
                let surf = self
                    .ext_surface
                    .as_ref()
                    .ok_or_else(|| GpuError::ExternalSurface("External surface missing".into()))?;
                if !surf.initialized {
                    return Err(GpuError::ExternalSurface(
                        "External surface has not been initialized".into(),
                    ));
                }
                (surf.image, vk::ImageLayout::GENERAL)
            }
            #[cfg(not(windows))]
            {
                return Err(GpuError::ExternalSurface("External surface unsupported".into()));
            }
        } else {
            if self.out_img.layout == vk::ImageLayout::UNDEFINED {
                return Err(GpuError::ExternalSurface(
                    "Output image has not been initialized".into(),
                ));
            }
            (self.out_img.image, self.out_img.layout)
        };

        unsafe {
            self.device.reset_fences(&[self.fence])?;
            self.device
                .reset_command_buffer(self.command_buffer, vk::CommandBufferResetFlags::empty())?;
            self.device.begin_command_buffer(
                self.command_buffer,
                &vk::CommandBufferBeginInfo::default()
                    .flags(vk::CommandBufferUsageFlags::ONE_TIME_SUBMIT),
            )?;

            if old_layout != vk::ImageLayout::TRANSFER_SRC_OPTIMAL {
                let to_src = image_barrier(
                    src_img,
                    old_layout,
                    vk::ImageLayout::TRANSFER_SRC_OPTIMAL,
                    vk::AccessFlags::SHADER_WRITE,
                    vk::AccessFlags::TRANSFER_READ,
                );
                self.device.cmd_pipeline_barrier(
                    self.command_buffer,
                    vk::PipelineStageFlags::COMPUTE_SHADER,
                    vk::PipelineStageFlags::TRANSFER,
                    vk::DependencyFlags::empty(),
                    &[],
                    &[],
                    &[to_src],
                );
            }

            let copy = vk::BufferImageCopy::default()
                .image_subresource(vk::ImageSubresourceLayers {
                    aspect_mask: vk::ImageAspectFlags::COLOR,
                    mip_level: 0,
                    base_array_layer: 0,
                    layer_count: 1,
                })
                .image_offset(vk::Offset3D {
                    x: x0 as i32,
                    y: y0 as i32,
                    z: 0,
                })
                .image_extent(vk::Extent3D {
                    width: copy_w,
                    height: copy_h,
                    depth: 1,
                });
            self.device.cmd_copy_image_to_buffer(
                self.command_buffer,
                src_img,
                vk::ImageLayout::TRANSFER_SRC_OPTIMAL,
                self.readback_buf.buffer,
                &[copy],
            );

            if using_ext {
                let back = image_barrier(
                    src_img,
                    vk::ImageLayout::TRANSFER_SRC_OPTIMAL,
                    vk::ImageLayout::GENERAL,
                    vk::AccessFlags::TRANSFER_READ,
                    vk::AccessFlags::empty(),
                );
                self.device.cmd_pipeline_barrier(
                    self.command_buffer,
                    vk::PipelineStageFlags::TRANSFER,
                    vk::PipelineStageFlags::BOTTOM_OF_PIPE,
                    vk::DependencyFlags::empty(),
                    &[],
                    &[],
                    &[back],
                );
            }
            self.device.end_command_buffer(self.command_buffer)?;

            #[cfg(windows)]
            if using_ext {
                let surf = self.ext_surface.as_ref().expect("external surface");
                let syncs = [surf.memory];
                let keys = [0u64];
                let timeouts = [5_000u32];
                let mut km = vk::Win32KeyedMutexAcquireReleaseInfoKHR::default()
                    .acquire_syncs(&syncs)
                    .acquire_keys(&keys)
                    .acquire_timeouts(&timeouts)
                    .release_syncs(&syncs)
                    .release_keys(&keys);
                let submit = vk::SubmitInfo::default()
                    .push_next(&mut km)
                    .command_buffers(std::slice::from_ref(&self.command_buffer));
                self.device.queue_submit(self.queue, &[submit], self.fence)?;
            } else {
                let submit = vk::SubmitInfo::default()
                    .command_buffers(std::slice::from_ref(&self.command_buffer));
                self.device.queue_submit(self.queue, &[submit], self.fence)?;
            }

            #[cfg(not(windows))]
            {
                let submit = vk::SubmitInfo::default()
                    .command_buffers(std::slice::from_ref(&self.command_buffer));
                self.device.queue_submit(self.queue, &[submit], self.fence)?;
            }
            self.device.wait_for_fences(&[self.fence], true, u64::MAX)?;
        }
        if !using_ext {
            self.out_img.layout = vk::ImageLayout::TRANSFER_SRC_OPTIMAL;
        }

        let raw = self.output_rgba_slice(copy_w, copy_h);
        // Place copied subrect into centered side x side grid (edge pixels clamped).
        let mut grid = vec![0u8; (side * side * 4) as usize];
        let max_y = (y0 + copy_h - 1) as i64;
        let max_x = (x0 + copy_w - 1) as i64;
        for dy in 0..side {
            let sy = ((clamped_cy as i64 - r as i64 + dy as i64).clamp(y0 as i64, max_y) as u32) - y0;
            for dx in 0..side {
                let sx = ((clamped_cx as i64 - r as i64 + dx as i64).clamp(x0 as i64, max_x) as u32) - x0;
                let si = ((sy * copy_w + sx) * 4) as usize;
                let di = ((dy * side + dx) * 4) as usize;
                grid[di..di + 4].copy_from_slice(&raw[si..si + 4]);
            }
        }
        Ok((side, side, grid))
    }

    /// Reads the entire last rendered RGBA8 output image (works for both Zero-Copy GPU and SHM,
    /// preserving tone mapping, display filters, alpha compositing, and compare wipe/SBS/diff).
    pub fn read_last_output_rgba(&mut self) -> Result<(u32, u32, Vec<u8>), GpuError> {
        let (out_w, out_h) = self.last_out_dims;
        if out_w == 0 || out_h == 0 {
            return Err(GpuError::ExternalSurface("No frame rendered yet".into()));
        }
        let rb_need = checked_rgba8_byte_len_u64(out_w, out_h)?;
        if rb_need > self.readback_buf.size {
            let alloc_size = checked_next_pow2_u64(rb_need)?;
            let next = unsafe {
                HostBuffer::create(
                    &self.device,
                    &self.mem_props,
                    alloc_size,
                    vk::BufferUsageFlags::TRANSFER_DST,
                    true,
                    false,
                )?
            };
            unsafe { self.readback_buf.destroy(&self.device) };
            self.readback_buf = next;
        }

        let using_ext = self.last_out_is_external;
        let (src_img, old_layout) = if using_ext {
            #[cfg(windows)]
            {
                let surf = self
                    .ext_surface
                    .as_ref()
                    .ok_or_else(|| GpuError::ExternalSurface("External surface missing".into()))?;
                if !surf.initialized {
                    return Err(GpuError::ExternalSurface(
                        "External surface has not been initialized".into(),
                    ));
                }
                (surf.image, vk::ImageLayout::GENERAL)
            }
            #[cfg(not(windows))]
            {
                return Err(GpuError::ExternalSurface("External surface unsupported".into()));
            }
        } else {
            if self.out_img.layout == vk::ImageLayout::UNDEFINED {
                return Err(GpuError::ExternalSurface(
                    "Output image has not been initialized".into(),
                ));
            }
            (self.out_img.image, self.out_img.layout)
        };

        unsafe {
            self.device.reset_fences(&[self.fence])?;
            self.device
                .reset_command_buffer(self.command_buffer, vk::CommandBufferResetFlags::empty())?;
            self.device.begin_command_buffer(
                self.command_buffer,
                &vk::CommandBufferBeginInfo::default()
                    .flags(vk::CommandBufferUsageFlags::ONE_TIME_SUBMIT),
            )?;

            if old_layout != vk::ImageLayout::TRANSFER_SRC_OPTIMAL {
                let to_src = image_barrier(
                    src_img,
                    old_layout,
                    vk::ImageLayout::TRANSFER_SRC_OPTIMAL,
                    vk::AccessFlags::SHADER_WRITE,
                    vk::AccessFlags::TRANSFER_READ,
                );
                self.device.cmd_pipeline_barrier(
                    self.command_buffer,
                    vk::PipelineStageFlags::COMPUTE_SHADER,
                    vk::PipelineStageFlags::TRANSFER,
                    vk::DependencyFlags::empty(),
                    &[],
                    &[],
                    &[to_src],
                );
            }

            let copy = vk::BufferImageCopy::default()
                .image_subresource(vk::ImageSubresourceLayers {
                    aspect_mask: vk::ImageAspectFlags::COLOR,
                    mip_level: 0,
                    base_array_layer: 0,
                    layer_count: 1,
                })
                .image_extent(vk::Extent3D {
                    width: out_w,
                    height: out_h,
                    depth: 1,
                });
            self.device.cmd_copy_image_to_buffer(
                self.command_buffer,
                src_img,
                vk::ImageLayout::TRANSFER_SRC_OPTIMAL,
                self.readback_buf.buffer,
                &[copy],
            );

            if using_ext {
                let back = image_barrier(
                    src_img,
                    vk::ImageLayout::TRANSFER_SRC_OPTIMAL,
                    vk::ImageLayout::GENERAL,
                    vk::AccessFlags::TRANSFER_READ,
                    vk::AccessFlags::empty(),
                );
                self.device.cmd_pipeline_barrier(
                    self.command_buffer,
                    vk::PipelineStageFlags::TRANSFER,
                    vk::PipelineStageFlags::BOTTOM_OF_PIPE,
                    vk::DependencyFlags::empty(),
                    &[],
                    &[],
                    &[back],
                );
            }
            self.device.end_command_buffer(self.command_buffer)?;

            #[cfg(windows)]
            if using_ext {
                let surf = self.ext_surface.as_ref().expect("external surface");
                let syncs = [surf.memory];
                let keys = [0u64];
                let timeouts = [5_000u32];
                let mut km = vk::Win32KeyedMutexAcquireReleaseInfoKHR::default()
                    .acquire_syncs(&syncs)
                    .acquire_keys(&keys)
                    .acquire_timeouts(&timeouts)
                    .release_syncs(&syncs)
                    .release_keys(&keys);
                let submit = vk::SubmitInfo::default()
                    .push_next(&mut km)
                    .command_buffers(std::slice::from_ref(&self.command_buffer));
                self.device.queue_submit(self.queue, &[submit], self.fence)?;
            } else {
                let submit = vk::SubmitInfo::default()
                    .command_buffers(std::slice::from_ref(&self.command_buffer));
                self.device.queue_submit(self.queue, &[submit], self.fence)?;
            }

            #[cfg(not(windows))]
            {
                let submit = vk::SubmitInfo::default()
                    .command_buffers(std::slice::from_ref(&self.command_buffer));
                self.device.queue_submit(self.queue, &[submit], self.fence)?;
            }
            self.device.wait_for_fences(&[self.fence], true, u64::MAX)?;
        }
        if !using_ext {
            self.out_img.layout = vk::ImageLayout::TRANSFER_SRC_OPTIMAL;
        }

        let rgba = self.output_rgba_slice(out_w, out_h).to_vec();
        Ok((out_w, out_h, rgba))
    }

    /// Reads simultaneous Slot A and Slot B patches directly from VRAM compare slots
    /// using the exact same alignment math as compare.wgsl, for Dual A|B Loupe & A/B/Δ HUD.
    pub fn read_compare_patches(
        &mut self,
        cx: u32,
        cy: u32,
        radius: u32,
        mode: CompareMode,
        size_align: CompareSizeAlign,
        slot_a_pinned: bool,
    ) -> Result<ComparePatchesOutput, GpuError> {
        let (a_w, a_h) = if slot_a_pinned {
            if !self.pinned_valid {
                return Err(GpuError::ExternalSurface("No pinned snapshot in VRAM".into()));
            }
            let p = self
                .pinned_img
                .as_ref()
                .ok_or_else(|| GpuError::ExternalSurface("No pinned snapshot in VRAM".into()))?;
            (p.width, p.height)
        } else {
            if self.slot_a_key.is_none() {
                return Err(GpuError::ExternalSurface("Compare Slot A not rendered".into()));
            }
            (self.slot_a_img.width, self.slot_a_img.height)
        };
        if self.slot_b_key.is_none() {
            return Err(GpuError::ExternalSurface("Compare Slot B not rendered".into()));
        }
        let (b_w, b_h) = (self.slot_b_img.width, self.slot_b_img.height);

        let target_w = a_w.max(b_w).max(1);
        let target_h = a_h.max(b_h).max(1);
        let lx = if mode == CompareMode::SideBySide {
            let local_x = if cx < target_w { cx } else { cx.saturating_sub(target_w) };
            local_x.min(target_w - 1)
        } else {
            cx.min(target_w - 1)
        };
        let ly = cy.min(target_h - 1);
        let r = radius.clamp(1, 32);
        let side = r * 2 + 1;

        let (rgba_a, center_a) = self.read_fp16_slot_patch(
            if slot_a_pinned { 2 } else { 0 },
            lx,
            ly,
            r,
            target_w,
            target_h,
            size_align,
        )?;
        let (rgba_b, center_b) =
            self.read_fp16_slot_patch(1, lx, ly, r, target_w, target_h, size_align)?;

        Ok(ComparePatchesOutput {
            width: side,
            height: side,
            rgba_a,
            rgba_b,
            center_a,
            center_b,
        })
    }

    #[allow(clippy::too_many_arguments)]
    fn read_fp16_slot_patch(
        &mut self,
        which: u8, // 0=slot_a, 1=slot_b, 2=pinned
        cx: u32,
        cy: u32,
        radius: u32,
        target_w: u32,
        target_h: u32,
        size_align: CompareSizeAlign,
    ) -> Result<(Vec<u8>, [u8; 3]), GpuError> {
        let (src_img, src_w, src_h, old_layout) = match which {
            0 => (self.slot_a_img.image, self.slot_a_img.width, self.slot_a_img.height, self.slot_a_img.layout),
            1 => (self.slot_b_img.image, self.slot_b_img.width, self.slot_b_img.height, self.slot_b_img.layout),
            _ => {
                if !self.pinned_valid {
                    return Err(GpuError::ExternalSurface("Pinned snapshot missing".into()));
                }
                let p = self
                    .pinned_img
                    .as_ref()
                    .ok_or_else(|| GpuError::ExternalSurface("Pinned snapshot missing".into()))?;
                (p.image, p.width, p.height, p.layout)
            }
        };

        let r = radius as i32;
        let side = (r * 2 + 1) as u32;
        let mut min_sx = i32::MAX;
        let mut min_sy = i32::MAX;
        let mut max_sx = i32::MIN;
        let mut max_sy = i32::MIN;

        let map_coord = |vx: i32, vy: i32| -> Option<(f32, f32)> {
            if vx < 0 || vy < 0 || vx >= target_w as i32 || vy >= target_h as i32 {
                return None;
            }
            if src_w == target_w && src_h == target_h {
                return Some((vx as f32, vy as f32));
            }
            if size_align == CompareSizeAlign::Center1To1 {
                let ox = (target_w as i32 - src_w as i32) / 2;
                let oy = (target_h as i32 - src_h as i32) / 2;
                let sx = vx - ox;
                let sy = vy - oy;
                if sx < 0 || sy < 0 || sx >= src_w as i32 || sy >= src_h as i32 {
                    return None;
                }
                return Some((sx as f32, sy as f32));
            }
            let scale = (target_w as f32 / src_w as f32).min(target_h as f32 / src_h as f32);
            let fit_w = src_w as f32 * scale;
            let fit_h = src_h as f32 * scale;
            let off_x = (target_w as f32 - fit_w) * 0.5;
            let off_y = (target_h as f32 - fit_h) * 0.5;
            let lx = (vx as f32 + 0.5) - off_x;
            let ly = (vy as f32 + 0.5) - off_y;
            if lx < 0.0 || ly < 0.0 || lx > fit_w || ly > fit_h {
                return None;
            }
            let fx = (lx / fit_w) * src_w as f32 - 0.5;
            let fy = (ly / fit_h) * src_h as f32 - 0.5;
            Some((fx, fy))
        };

        for dy in 0..side as i32 {
            let vy = cy as i32 - r + dy;
            for dx in 0..side as i32 {
                let vx = cx as i32 - r + dx;
                if let Some((fx, fy)) = map_coord(vx, vy) {
                    let x0 = (fx.floor() as i32).clamp(0, src_w as i32 - 1);
                    let y0 = (fy.floor() as i32).clamp(0, src_h as i32 - 1);
                    let x1 = (x0 + 1).min(src_w as i32 - 1);
                    let y1 = (y0 + 1).min(src_h as i32 - 1);
                    min_sx = min_sx.min(x0);
                    min_sy = min_sy.min(y0);
                    max_sx = max_sx.max(x1);
                    max_sy = max_sy.max(y1);
                }
            }
        }

        let mut grid = vec![0u8; (side * side * 4) as usize];
        for px in grid.as_chunks_mut::<4>().0 {
            px[3] = 255;
        }
        if min_sx > max_sx || min_sy > max_sy {
            return Ok((grid, [0, 0, 0]));
        }

        let x0 = min_sx as u32;
        let y0 = min_sy as u32;
        let copy_w = (max_sx - min_sx + 1) as u32;
        let copy_h = (max_sy - min_sy + 1) as u32;
        let rb_need = (copy_w as u64)
            .checked_mul(copy_h as u64)
            .and_then(|px| px.checked_mul(8))
            .ok_or_else(|| GpuError::ExternalSurface("FP16 patch readback size overflow".into()))?;
        if rb_need > self.readback_buf.size {
            let alloc_size = checked_next_pow2_u64(rb_need)?;
            let next = unsafe {
                HostBuffer::create(
                    &self.device,
                    &self.mem_props,
                    alloc_size,
                    vk::BufferUsageFlags::TRANSFER_DST,
                    true,
                    false,
                )?
            };
            unsafe { self.readback_buf.destroy(&self.device) };
            self.readback_buf = next;
        }

        unsafe {
            self.device.reset_fences(&[self.fence])?;
            self.device
                .reset_command_buffer(self.command_buffer, vk::CommandBufferResetFlags::empty())?;
            self.device.begin_command_buffer(
                self.command_buffer,
                &vk::CommandBufferBeginInfo::default()
                    .flags(vk::CommandBufferUsageFlags::ONE_TIME_SUBMIT),
            )?;

            let to_src = image_barrier(
                src_img,
                old_layout,
                vk::ImageLayout::TRANSFER_SRC_OPTIMAL,
                vk::AccessFlags::SHADER_READ,
                vk::AccessFlags::TRANSFER_READ,
            );
            self.device.cmd_pipeline_barrier(
                self.command_buffer,
                vk::PipelineStageFlags::COMPUTE_SHADER,
                vk::PipelineStageFlags::TRANSFER,
                vk::DependencyFlags::empty(),
                &[],
                &[],
                &[to_src],
            );

            let copy = vk::BufferImageCopy::default()
                .image_subresource(vk::ImageSubresourceLayers {
                    aspect_mask: vk::ImageAspectFlags::COLOR,
                    mip_level: 0,
                    base_array_layer: 0,
                    layer_count: 1,
                })
                .image_offset(vk::Offset3D {
                    x: x0 as i32,
                    y: y0 as i32,
                    z: 0,
                })
                .image_extent(vk::Extent3D {
                    width: copy_w,
                    height: copy_h,
                    depth: 1,
                });
            self.device.cmd_copy_image_to_buffer(
                self.command_buffer,
                src_img,
                vk::ImageLayout::TRANSFER_SRC_OPTIMAL,
                self.readback_buf.buffer,
                &[copy],
            );

            let back = image_barrier(
                src_img,
                vk::ImageLayout::TRANSFER_SRC_OPTIMAL,
                vk::ImageLayout::SHADER_READ_ONLY_OPTIMAL,
                vk::AccessFlags::TRANSFER_READ,
                vk::AccessFlags::SHADER_READ,
            );
            self.device.cmd_pipeline_barrier(
                self.command_buffer,
                vk::PipelineStageFlags::TRANSFER,
                vk::PipelineStageFlags::COMPUTE_SHADER,
                vk::DependencyFlags::empty(),
                &[],
                &[],
                &[back],
            );
            self.device.end_command_buffer(self.command_buffer)?;

            let submit = vk::SubmitInfo::default()
                .command_buffers(std::slice::from_ref(&self.command_buffer));
            self.device.queue_submit(self.queue, &[submit], self.fence)?;
            self.device.wait_for_fences(&[self.fence], true, u64::MAX)?;
        }

        let raw_bytes = unsafe {
            std::slice::from_raw_parts(self.readback_buf.mapped, (copy_w * copy_h * 8) as usize)
        };
        let load_rgb = |sx: i32, sy: i32| -> [f32; 3] {
            let rx = (sx as u32 - x0) as usize;
            let ry = (sy as u32 - y0) as usize;
            let base = (ry * copy_w as usize + rx) * 8;
            let r_bits = u16::from_le_bytes([raw_bytes[base], raw_bytes[base + 1]]);
            let g_bits = u16::from_le_bytes([raw_bytes[base + 2], raw_bytes[base + 3]]);
            let b_bits = u16::from_le_bytes([raw_bytes[base + 4], raw_bytes[base + 5]]);
            [f16_to_f32(r_bits), f16_to_f32(g_bits), f16_to_f32(b_bits)]
        };

        for dy in 0..side as i32 {
            let vy = cy as i32 - r + dy;
            for dx in 0..side as i32 {
                let vx = cx as i32 - r + dx;
                if let Some((fx, fy)) = map_coord(vx, vy) {
                    let sx0 = (fx.floor() as i32).clamp(0, src_w as i32 - 1);
                    let sy0 = (fy.floor() as i32).clamp(0, src_h as i32 - 1);
                    let sx1 = (sx0 + 1).min(src_w as i32 - 1);
                    let sy1 = (sy0 + 1).min(src_h as i32 - 1);
                    let tx = (fx - sx0 as f32).clamp(0.0, 1.0);
                    let ty = (fy - sy0 as f32).clamp(0.0, 1.0);
                    let p00 = load_rgb(sx0, sy0);
                    let p10 = load_rgb(sx1, sy0);
                    let p01 = load_rgb(sx0, sy1);
                    let p11 = load_rgb(sx1, sy1);
                    let di = ((dy as u32 * side + dx as u32) * 4) as usize;
                    for c_idx in 0..3 {
                        let top = p00[c_idx] * (1.0 - tx) + p10[c_idx] * tx;
                        let bot = p01[c_idx] * (1.0 - tx) + p11[c_idx] * tx;
                        let v = (top * (1.0 - ty) + bot * ty).clamp(0.0, 1.0);
                        grid[di + c_idx] = (v * 255.0).round() as u8;
                    }
                    grid[di + 3] = 255;
                }
            }
        }

        let ci = ((radius * side + radius) * 4) as usize;
        let center = [grid[ci], grid[ci + 1], grid[ci + 2]];
        Ok((grid, center))
    }

    pub fn pin_snapshot(
        &mut self,
        frame: &VsFrameRef,
        alpha_frame: Option<&VsFrameRef>,
        cache_key: Option<(u64, u32, u32)>,
        color: &FrameColorProps,
        view: &RenderViewParams,
    ) -> Result<(u32, u32), GpuError> {
        let w = frame.width(0);
        let h = frame.height(0);
        self.pinned_valid = false;
        let _ = self.render_frame_internal(
            frame,
            alpha_frame,
            cache_key,
            color,
            view,
            false,
            false,
            0,
            Fp16Target::Pinned,
        )?;
        self.pinned_valid = true;
        Ok((w, h))
    }

    #[allow(clippy::too_many_arguments)]
    pub fn render_compare(
        &mut self,
        slot_a_pinned: bool,
        slot_a: Option<CompareSlotInput<'_>>,
        slot_b: CompareSlotInput<'_>,
        compare: &CompareParams,
        use_external_surface: bool,
        need_readback: bool,
    ) -> Result<(u32, u32, GpuRenderTimings), GpuError> {
        let t_total0 = Instant::now();
        let mut total_upload_ms = 0.0;

        let (a_w, a_h) = if slot_a_pinned {
            if !self.pinned_valid {
                return Err(GpuError::ExternalSurface("No pinned snapshot in VRAM".into()));
            }
            let p = self
                .pinned_img
                .as_ref()
                .ok_or_else(|| GpuError::ExternalSurface("No pinned snapshot in VRAM".into()))?;
            (p.width, p.height)
        } else {
            let s = slot_a
                .ok_or_else(|| GpuError::ExternalSurface("Slot A frame required".into()))?;
            let (ga, oa, fa) = s.key;
            let key_a = SlotRenderKey {
                generation: ga,
                output_index: oa,
                frame_number: fa,
                has_alpha: s.alpha_frame.is_some(),
                view: s.view.clone(),
            };
            let w = s.frame.width(0);
            let h = s.frame.height(0);
            if self.slot_a_key.as_ref() != Some(&key_a)
                || !self.slot_a_img.matches(w, h, vk::Format::R16G16B16A16_SFLOAT)
            {
                self.slot_a_key = None;
                let t = self.render_frame_internal(
                    s.frame,
                    s.alpha_frame,
                    Some((ga, oa as u32, fa)),
                    s.color,
                    s.view,
                    false,
                    false,
                    0,
                    Fp16Target::SlotA,
                )?;
                total_upload_ms += t.upload_ms;
                self.slot_a_key = Some(key_a);
            }
            (w, h)
        };

        let (gb, ob, fb) = slot_b.key;
        let key_b = SlotRenderKey {
            generation: gb,
            output_index: ob,
            frame_number: fb,
            has_alpha: slot_b.alpha_frame.is_some(),
            view: slot_b.view.clone(),
        };
        let b_w = slot_b.frame.width(0);
        let b_h = slot_b.frame.height(0);
        if self.slot_b_key.as_ref() != Some(&key_b)
            || !self.slot_b_img.matches(b_w, b_h, vk::Format::R16G16B16A16_SFLOAT)
        {
            self.slot_b_key = None;
            let t = self.render_frame_internal(
                slot_b.frame,
                slot_b.alpha_frame,
                Some((gb, ob as u32, fb)),
                slot_b.color,
                slot_b.view,
                false,
                false,
                1,
                Fp16Target::SlotB,
            )?;
            total_upload_ms += t.upload_ms;
            self.slot_b_key = Some(key_b);
        }

        let max_w = a_w.max(b_w);
        let out_w = if compare.mode == CompareMode::SideBySide {
            max_w
                .checked_mul(2)
                .ok_or_else(|| GpuError::ExternalSurface("Side-by-side output width overflow".into()))?
        } else {
            max_w
        };
        let out_h = a_h.max(b_h);
        if out_w == 0 || out_h == 0 {
            return Err(GpuError::ExternalSurface(format!(
                "Invalid compare output dimensions: {out_w}x{out_h}"
            )));
        }

        let using_external = self.ensure_output_target(out_w, out_h, need_readback, use_external_surface)?;

        let a_view = if slot_a_pinned {
            self.pinned_img.as_ref().expect("pinned").view
        } else {
            self.slot_a_img.view
        };
        let b_view = self.slot_b_img.view;
        let (out_vk_img, out_view, out_old_layout) = self.acquire_output_view_and_layout(using_external);

        let desired_views = (a_view, b_view, out_view);
        if self.bound_compare_views != desired_views {
            let u_info = vk::DescriptorBufferInfo::default()
                .buffer(self.compare_uniform_buf.buffer)
                .range(vk::WHOLE_SIZE);
            let a_info = vk::DescriptorImageInfo::default()
                .image_view(a_view)
                .image_layout(vk::ImageLayout::SHADER_READ_ONLY_OPTIMAL);
            let b_info = vk::DescriptorImageInfo::default()
                .image_view(b_view)
                .image_layout(vk::ImageLayout::SHADER_READ_ONLY_OPTIMAL);
            let o_info = vk::DescriptorImageInfo::default()
                .image_view(out_view)
                .image_layout(vk::ImageLayout::GENERAL);
            let writes = [
                vk::WriteDescriptorSet::default()
                    .dst_set(self.compare_desc_set)
                    .dst_binding(0)
                    .descriptor_type(vk::DescriptorType::UNIFORM_BUFFER)
                    .buffer_info(std::slice::from_ref(&u_info)),
                vk::WriteDescriptorSet::default()
                    .dst_set(self.compare_desc_set)
                    .dst_binding(1)
                    .descriptor_type(vk::DescriptorType::SAMPLED_IMAGE)
                    .image_info(std::slice::from_ref(&a_info)),
                vk::WriteDescriptorSet::default()
                    .dst_set(self.compare_desc_set)
                    .dst_binding(2)
                    .descriptor_type(vk::DescriptorType::SAMPLED_IMAGE)
                    .image_info(std::slice::from_ref(&b_info)),
                vk::WriteDescriptorSet::default()
                    .dst_set(self.compare_desc_set)
                    .dst_binding(3)
                    .descriptor_type(vk::DescriptorType::STORAGE_IMAGE)
                    .image_info(std::slice::from_ref(&o_info)),
            ];
            unsafe { self.device.update_descriptor_sets(&writes, &[]) };
            self.bound_compare_views = desired_views;
        }

        let uniforms = CompareUniforms {
            out_w,
            out_h,
            a_w,
            a_h,
            b_w,
            b_h,
            mode: match compare.mode {
                CompareMode::Wipe => 0,
                CompareMode::SideBySide => 1,
                CompareMode::Difference => 2,
                CompareMode::Blink => 3,
            },
            diff_style: match compare.diff_style {
                DiffStyle::Absolute => 0,
                DiffStyle::Signed => 1,
                DiffStyle::Heatmap => 2,
            },
            blink_show_b: u32::from(compare.blink_show_b),
            size_align: match compare.size_align {
                CompareSizeAlign::UniformFit => 0,
                CompareSizeAlign::Center1To1 => 1,
            },
            split_ratio: compare.split_ratio,
            diff_gain: compare.diff_gain,
        };
        let u_bytes = bytemuck::bytes_of(&uniforms);
        unsafe {
            std::ptr::copy_nonoverlapping(u_bytes.as_ptr(), self.compare_uniform_buf.mapped, u_bytes.len());
        }

        let t_disp0 = Instant::now();
        unsafe {
            self.device.reset_fences(&[self.fence])?;
            self.device
                .reset_command_buffer(self.command_buffer, vk::CommandBufferResetFlags::empty())?;
            self.device.begin_command_buffer(
                self.command_buffer,
                &vk::CommandBufferBeginInfo::default()
                    .flags(vk::CommandBufferUsageFlags::ONE_TIME_SUBMIT),
            )?;
            if self.timestamp_supported {
                self.device
                    .cmd_reset_query_pool(self.command_buffer, self.query_pool, 0, 2);
            }

            let to_general = image_barrier(
                out_vk_img,
                out_old_layout,
                vk::ImageLayout::GENERAL,
                vk::AccessFlags::empty(),
                vk::AccessFlags::SHADER_WRITE,
            );
            self.device.cmd_pipeline_barrier(
                self.command_buffer,
                vk::PipelineStageFlags::TOP_OF_PIPE,
                vk::PipelineStageFlags::COMPUTE_SHADER,
                vk::DependencyFlags::empty(),
                &[],
                &[],
                &[to_general],
            );

            self.device.cmd_bind_pipeline(
                self.command_buffer,
                vk::PipelineBindPoint::COMPUTE,
                self.compare_pipeline,
            );
            self.device.cmd_bind_descriptor_sets(
                self.command_buffer,
                vk::PipelineBindPoint::COMPUTE,
                self.compare_pipeline_layout,
                0,
                &[self.compare_desc_set],
                &[],
            );
            if self.timestamp_supported {
                self.device.cmd_write_timestamp(
                    self.command_buffer,
                    vk::PipelineStageFlags::COMPUTE_SHADER,
                    self.query_pool,
                    0,
                );
            }
            self.device.cmd_dispatch(
                self.command_buffer,
                out_w.div_ceil(16),
                out_h.div_ceil(16),
                1,
            );
            if self.timestamp_supported {
                self.device.cmd_write_timestamp(
                    self.command_buffer,
                    vk::PipelineStageFlags::COMPUTE_SHADER,
                    self.query_pool,
                    1,
                );
            }

            if need_readback {
                let to_src = image_barrier(
                    out_vk_img,
                    vk::ImageLayout::GENERAL,
                    vk::ImageLayout::TRANSFER_SRC_OPTIMAL,
                    vk::AccessFlags::SHADER_WRITE,
                    vk::AccessFlags::TRANSFER_READ,
                );
                self.device.cmd_pipeline_barrier(
                    self.command_buffer,
                    vk::PipelineStageFlags::COMPUTE_SHADER,
                    vk::PipelineStageFlags::TRANSFER,
                    vk::DependencyFlags::empty(),
                    &[],
                    &[],
                    &[to_src],
                );
                let copy = vk::BufferImageCopy::default()
                    .image_subresource(vk::ImageSubresourceLayers {
                        aspect_mask: vk::ImageAspectFlags::COLOR,
                        mip_level: 0,
                        base_array_layer: 0,
                        layer_count: 1,
                    })
                    .image_extent(vk::Extent3D {
                        width: out_w,
                        height: out_h,
                        depth: 1,
                    });
                self.device.cmd_copy_image_to_buffer(
                    self.command_buffer,
                    out_vk_img,
                    vk::ImageLayout::TRANSFER_SRC_OPTIMAL,
                    self.readback_buf.buffer,
                    &[copy],
                );
                if using_external {
                    let back = image_barrier(
                        out_vk_img,
                        vk::ImageLayout::TRANSFER_SRC_OPTIMAL,
                        vk::ImageLayout::GENERAL,
                        vk::AccessFlags::TRANSFER_READ,
                        vk::AccessFlags::empty(),
                    );
                    self.device.cmd_pipeline_barrier(
                        self.command_buffer,
                        vk::PipelineStageFlags::TRANSFER,
                        vk::PipelineStageFlags::BOTTOM_OF_PIPE,
                        vk::DependencyFlags::empty(),
                        &[],
                        &[],
                        &[back],
                    );
                }
            } else if using_external {
                let flush = image_barrier(
                    out_vk_img,
                    vk::ImageLayout::GENERAL,
                    vk::ImageLayout::GENERAL,
                    vk::AccessFlags::SHADER_WRITE,
                    vk::AccessFlags::MEMORY_READ,
                );
                self.device.cmd_pipeline_barrier(
                    self.command_buffer,
                    vk::PipelineStageFlags::COMPUTE_SHADER,
                    vk::PipelineStageFlags::ALL_COMMANDS,
                    vk::DependencyFlags::empty(),
                    &[],
                    &[],
                    &[flush],
                );
            }

            self.device.end_command_buffer(self.command_buffer)?;

            #[cfg(windows)]
            if using_external {
                let surf = self.ext_surface.as_ref().expect("external surface");
                let syncs = [surf.memory];
                let keys = [0u64];
                let timeouts = [5_000u32];
                let mut km = vk::Win32KeyedMutexAcquireReleaseInfoKHR::default()
                    .acquire_syncs(&syncs)
                    .acquire_keys(&keys)
                    .acquire_timeouts(&timeouts)
                    .release_syncs(&syncs)
                    .release_keys(&keys);
                let submit = vk::SubmitInfo::default()
                    .push_next(&mut km)
                    .command_buffers(std::slice::from_ref(&self.command_buffer));
                self.device.queue_submit(self.queue, &[submit], self.fence)?;
            } else {
                let submit = vk::SubmitInfo::default()
                    .command_buffers(std::slice::from_ref(&self.command_buffer));
                self.device.queue_submit(self.queue, &[submit], self.fence)?;
            }

            #[cfg(not(windows))]
            {
                let submit = vk::SubmitInfo::default()
                    .command_buffers(std::slice::from_ref(&self.command_buffer));
                self.device.queue_submit(self.queue, &[submit], self.fence)?;
            }
            self.device.wait_for_fences(&[self.fence], true, u64::MAX)?;
        }
        if using_external {
            #[cfg(windows)]
            if let Some(surf) = self.ext_surface.as_mut() {
                surf.initialized = true;
            }
        } else {
            self.out_img.layout = if need_readback {
                vk::ImageLayout::TRANSFER_SRC_OPTIMAL
            } else {
                vk::ImageLayout::GENERAL
            };
        }
        let dispatch_ms = t_disp0.elapsed().as_secs_f64() * 1000.0;

        let mut timestamps = [0u64; 2];
        let gpu_kernel_ms = unsafe {
            if self.timestamp_supported
                && self
                    .device
                    .get_query_pool_results(
                        self.query_pool,
                        0,
                        &mut timestamps,
                        vk::QueryResultFlags::TYPE_64,
                    )
                    .is_ok()
                && timestamps[1] >= timestamps[0]
            {
                ((timestamps[1] - timestamps[0]) as f64)
                    * (self.timestamp_period_ns as f64)
                    / 1_000_000.0
            } else {
                dispatch_ms
            }
        };

        let external_surface = if using_external {
            #[cfg(windows)]
            {
                if let Some(s) = self.ext_surface.as_mut() {
                    let handle = s.ensure_ui_handle()?;
                    Some(SharedSurfaceInfo {
                        surface_id: s.surface_id,
                        handle,
                        width: s.width,
                        height: s.height,
                        keyed_mutex: true,
                    })
                } else {
                    None
                }
            }
            #[cfg(not(windows))]
            {
                None
            }
        } else {
            None
        };

        self.last_out_is_external = using_external;
        self.last_out_dims = (out_w, out_h);

        Ok((
            out_w,
            out_h,
            GpuRenderTimings {
                upload_ms: total_upload_ms,
                dispatch_ms,
                gpu_kernel_ms,
                total_ms: t_total0.elapsed().as_secs_f64() * 1000.0,
                external_surface,
            },
        ))
    }

    fn ensure_output_target(
        &mut self,
        out_w: u32,
        out_h: u32,
        need_readback: bool,
        use_external: bool,
    ) -> Result<bool, GpuError> {
        if need_readback {
            let rb_need = checked_rgba8_byte_len_u64(out_w, out_h)?;
            if rb_need > self.readback_buf.size {
                let alloc_size = checked_next_pow2_u64(rb_need)?;
                let next = unsafe {
                    HostBuffer::create(
                        &self.device,
                        &self.mem_props,
                        alloc_size,
                        vk::BufferUsageFlags::TRANSFER_DST,
                        true,
                        false,
                    )?
                };
                unsafe { self.readback_buf.destroy(&self.device) };
                self.readback_buf = next;
            }
        }

        #[cfg(windows)]
        if use_external
            && let Some(alloc) = &self.ext_allocator
            && let Some(pid) = self.ui_pid
        {
            let need_new = self
                .ext_surface
                .as_ref()
                .is_none_or(|s| s.width != out_w || s.height != out_h);
            if need_new {
                let id = self.next_surface_id;
                let next = alloc.create_surface(
                    &self.device,
                    &self.mem_props,
                    id,
                    out_w,
                    out_h,
                    pid,
                )?;
                self.next_surface_id += 1;
                if let Some(mut old) = self.ext_surface.replace(next) {
                    unsafe { old.destroy(&self.device) };
                }
                self.bound_out_views = [vk::ImageView::null(); 2];
                self.bound_compare_views = (vk::ImageView::null(), vk::ImageView::null(), vk::ImageView::null());
                self.last_out_dims = (0, 0);
            }
            return Ok(true);
        }
        #[cfg(not(windows))]
        let _ = use_external;

        if !self.out_img.matches(out_w, out_h, vk::Format::R8G8B8A8_UNORM) {
            let next = unsafe {
                DeviceImage2D::create(
                    &self.device,
                    &self.mem_props,
                    out_w,
                    out_h,
                    vk::Format::R8G8B8A8_UNORM,
                    vk::ImageUsageFlags::STORAGE | vk::ImageUsageFlags::TRANSFER_SRC,
                )?
            };
            unsafe { self.out_img.destroy(&self.device) };
            self.out_img = next;
            self.bound_out_views = [vk::ImageView::null(); 2];
            self.bound_compare_views = (vk::ImageView::null(), vk::ImageView::null(), vk::ImageView::null());
            self.last_out_dims = (0, 0);
        }
        Ok(false)
    }

    fn acquire_output_view_and_layout(&self, using_external: bool) -> (vk::Image, vk::ImageView, vk::ImageLayout) {
        if using_external {
            #[cfg(windows)]
            {
                let surf = self.ext_surface.as_ref().expect("external surface");
                let old = if surf.initialized {
                    vk::ImageLayout::GENERAL
                } else {
                    vk::ImageLayout::UNDEFINED
                };
                (surf.image, surf.view, old)
            }
            #[cfg(not(windows))]
            {
                unreachable!()
            }
        } else {
            (self.out_img.image, self.out_img.view, self.out_img.layout)
        }
    }
}

fn ensure_slot_image(
    device: &ash::Device,
    mem_props: &vk::PhysicalDeviceMemoryProperties,
    slot: &mut DeviceImage2D,
    w: u32,
    h: u32,
) -> Result<(), GpuError> {
    if !slot.matches(w, h, vk::Format::R16G16B16A16_SFLOAT) {
        let usage = vk::ImageUsageFlags::STORAGE
            | vk::ImageUsageFlags::SAMPLED
            | vk::ImageUsageFlags::TRANSFER_SRC
            | vk::ImageUsageFlags::TRANSFER_DST;
        let next = unsafe {
            DeviceImage2D::create(device, mem_props, w, h, vk::Format::R16G16B16A16_SFLOAT, usage)?
        };
        unsafe { slot.destroy(device) };
        *slot = next;
    }
    Ok(())
}

impl Drop for VulkanVideoPipeline {
    fn drop(&mut self) {
        unsafe {
            let _ = self.device.device_wait_idle();
            #[cfg(windows)]
            if let Some(mut surf) = self.ext_surface.take() {
                surf.destroy(&self.device);
            }
            if let Some(mut pinned) = self.pinned_img.take() {
                pinned.destroy(&self.device);
            }
            self.uniform_buf.destroy(&self.device);
            self.compare_uniform_buf.destroy(&self.device);
            self.staging_buf.destroy(&self.device);
            self.readback_buf.destroy(&self.device);
            for bank in &mut self.plane_banks {
                for img in bank {
                    img.destroy(&self.device);
                }
            }
            for alpha in &mut self.alpha_banks {
                alpha.destroy(&self.device);
            }
            self.out_img.destroy(&self.device);
            self.export_img.destroy(&self.device);
            self.slot_a_img.destroy(&self.device);
            self.slot_b_img.destroy(&self.device);
            self.device.destroy_descriptor_pool(self.desc_pool, None);
            self.device.destroy_pipeline(self.pipeline, None);
            self.device.destroy_pipeline(self.pipeline_fp16, None);
            self.device.destroy_pipeline(self.compare_pipeline, None);
            self.device.destroy_pipeline_layout(self.pipeline_layout, None);
            self.device.destroy_pipeline_layout(self.compare_pipeline_layout, None);
            self.device.destroy_descriptor_set_layout(self.desc_set_layout, None);
            self.device.destroy_descriptor_set_layout(self.compare_desc_layout, None);
            self.device.destroy_query_pool(self.query_pool, None);
            self.device.destroy_fence(self.fence, None);
            self.device.destroy_command_pool(self.command_pool, None);
            self.device.destroy_device(None);
            self.instance.destroy_instance(None);
        }
    }
}

fn plane_vk_format(sample_type: i32, bytes_per_sample: usize) -> Result<(vk::Format, f32), GpuError> {
    match (sample_type, bytes_per_sample) {
        (0, 1) => Ok((vk::Format::R8_UNORM, 255.0)),
        (0, 2) => Ok((vk::Format::R16_UNORM, 65535.0)),
        (1, 2) => Ok((vk::Format::R16_SFLOAT, 1.0)),
        (1, 4) => Ok((vk::Format::R32_SFLOAT, 1.0)),
        _ => Err(GpuError::Shader(format!(
            "Unsupported plane format: sample_type={sample_type}, bps={bytes_per_sample}"
        ))),
    }
}

fn color_subresource_range() -> vk::ImageSubresourceRange {
    vk::ImageSubresourceRange {
        aspect_mask: vk::ImageAspectFlags::COLOR,
        base_mip_level: 0,
        level_count: 1,
        base_array_layer: 0,
        layer_count: 1,
    }
}

fn image_barrier<'a>(
    image: vk::Image,
    old_layout: vk::ImageLayout,
    new_layout: vk::ImageLayout,
    src_access: vk::AccessFlags,
    dst_access: vk::AccessFlags,
) -> vk::ImageMemoryBarrier<'a> {
    vk::ImageMemoryBarrier::default()
        .old_layout(old_layout)
        .new_layout(new_layout)
        .src_queue_family_index(vk::QUEUE_FAMILY_IGNORED)
        .dst_queue_family_index(vk::QUEUE_FAMILY_IGNORED)
        .image(image)
        .subresource_range(color_subresource_range())
        .src_access_mask(src_access)
        .dst_access_mask(dst_access)
}

pub(crate) fn find_memory_type(
    mem_props: &vk::PhysicalDeviceMemoryProperties,
    type_bits: u32,
    required: vk::MemoryPropertyFlags,
) -> Option<u32> {
    (0..mem_props.memory_type_count).find(|&i| {
        (type_bits & (1 << i)) != 0
            && mem_props.memory_types[i as usize]
                .property_flags
                .contains(required)
    })
}

fn find_memory_type_with_min_heap(
    mem_props: &vk::PhysicalDeviceMemoryProperties,
    type_bits: u32,
    required: vk::MemoryPropertyFlags,
    min_heap_bytes: u64,
) -> Option<u32> {
    (0..mem_props.memory_type_count).find(|&i| {
        if (type_bits & (1 << i)) == 0 {
            return false;
        }
        let mt = mem_props.memory_types[i as usize];
        mt.property_flags.contains(required)
            && mem_props.memory_heaps[mt.heap_index as usize].size >= min_heap_bytes
    })
}

fn f16_to_f32(h: u16) -> f32 {
    let sign = ((h >> 15) as u32) << 31;
    let exp = ((h >> 10) & 0x1F) as u32;
    let mant = (h & 0x03FF) as u32;
    let bits = if exp == 0 {
        if mant == 0 {
            sign
        } else {
            let mut m = mant;
            let mut e = 127 - 14;
            while (m & 0x0400) == 0 {
                m <<= 1;
                e -= 1;
            }
            m &= 0x03FF;
            sign | (e << 23) | (m << 13)
        }
    } else if exp == 31 {
        sign | (0xFF << 23) | (mant << 13)
    } else {
        sign | ((exp + 127 - 15) << 23) | (mant << 13)
    };
    f32::from_bits(bits)
}

fn compile_wgsl_to_spirv(source: &str) -> Result<Vec<u32>, GpuError> {
    let module = naga::front::wgsl::parse_str(source)
        .map_err(|e| GpuError::Shader(e.emit_to_string(source)))?;
    let info = naga::valid::Validator::new(
        naga::valid::ValidationFlags::all(),
        naga::valid::Capabilities::all(),
    )
    .validate(&module)
    .map_err(|e| GpuError::Shader(e.to_string()))?;

    let options = naga::back::spv::Options {
        lang_version: (1, 3),
        ..Default::default()
    };
    naga::back::spv::write_vec(&module, &info, &options, None)
        .map_err(|e| GpuError::Shader(e.to_string()))
}

fn checked_rgba8_byte_len_u64(width: u32, height: u32) -> Result<u64, GpuError> {
    (width as u64)
        .checked_mul(height as u64)
        .and_then(|px| px.checked_mul(4))
        .ok_or_else(|| GpuError::ExternalSurface(format!("Image byte size overflow: {width}x{height}")))
}

fn checked_next_pow2_u64(size: u64) -> Result<u64, GpuError> {
    size.checked_next_power_of_two()
        .ok_or_else(|| GpuError::ExternalSurface(format!("Buffer allocation size overflow: {size} bytes")))
}

fn validate_plane_layout(
    plane_index: usize,
    width: u32,
    height: u32,
    stride: usize,
    bps: usize,
    available_bytes: usize,
) -> Result<(u32, usize), GpuError> {
    if width == 0 || height == 0 {
        return Err(GpuError::ExternalSurface(format!(
            "Invalid plane {plane_index} dimensions: {width}x{height}"
        )));
    }
    if bps == 0 {
        return Err(GpuError::ExternalSurface(format!(
            "Invalid plane {plane_index} bytes-per-sample: 0"
        )));
    }
    let min_row_bytes = (width as usize)
        .checked_mul(bps)
        .ok_or_else(|| GpuError::ExternalSurface(format!("Plane {plane_index} row byte size overflow")))?;
    if stride < min_row_bytes || !stride.is_multiple_of(bps) {
        return Err(GpuError::ExternalSurface(format!(
            "Invalid plane {plane_index} stride {stride} for width={width}, bps={bps}"
        )));
    }
    let row_texels = u32::try_from(stride / bps).map_err(|_| {
        GpuError::ExternalSurface(format!("Plane {plane_index} stride exceeds u32 texels"))
    })?;
    let plane_len = (height as usize)
        .checked_mul(stride)
        .ok_or_else(|| GpuError::ExternalSurface(format!("Plane {plane_index} byte size overflow")))?;
    if available_bytes < plane_len {
        return Err(GpuError::ExternalSurface(format!(
            "Plane {plane_index} buffer too small: {available_bytes} < {plane_len}"
        )));
    }
    Ok((row_texels, plane_len))
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
struct PatchBounds {
    cx: u32,
    cy: u32,
    r: u32,
    side: u32,
    x0: u32,
    y0: u32,
    copy_w: u32,
    copy_h: u32,
}

fn compute_patch_bounds(cx: u32, cy: u32, radius: u32, out_w: u32, out_h: u32) -> PatchBounds {
    let r = radius.clamp(1, 32);
    let side = r * 2 + 1;
    let clamped_cx = cx.min(out_w.saturating_sub(1));
    let clamped_cy = cy.min(out_h.saturating_sub(1));
    let x0 = clamped_cx.saturating_sub(r);
    let y0 = clamped_cy.saturating_sub(r);
    let x1 = clamped_cx.saturating_add(r).min(out_w.saturating_sub(1));
    let y1 = clamped_cy.saturating_add(r).min(out_h.saturating_sub(1));
    let copy_w = (x1 - x0) + 1;
    let copy_h = (y1 - y0) + 1;
    PatchBounds {
        cx: clamped_cx,
        cy: clamped_cy,
        r,
        side,
        x0,
        y0,
        copy_w,
        copy_h,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn checked_size_helpers_handle_bounds_and_overflow() {
        assert_eq!(checked_rgba8_byte_len_u64(1920, 1080).unwrap(), 1920 * 1080 * 4);
        assert!(checked_rgba8_byte_len_u64(u32::MAX, u32::MAX).is_err());
        // u64::MAX / 2 + 1 cannot round up to next power of two without overflowing u64
        assert!(checked_next_pow2_u64((1u64 << 63) + 1).is_err());
        assert!(checked_next_pow2_u64(u64::MAX).is_err());
        assert_eq!(checked_next_pow2_u64(1u64 << 63).unwrap(), 1u64 << 63);
        assert_eq!(checked_next_pow2_u64(300).unwrap(), 512);
    }

    #[test]
    fn patch_bounds_clamp_large_and_edge_coordinates_safely() {
        // Out-of-bounds u32::MAX must clamp cleanly to bottom-right without negative i32 wrap
        let b = compute_patch_bounds(u32::MAX, u32::MAX, 7, 160, 90);
        assert_eq!(b.cx, 159);
        assert_eq!(b.cy, 89);
        assert_eq!(b.r, 7);
        assert_eq!(b.side, 15);
        assert_eq!(b.x0, 152);
        assert_eq!(b.y0, 82);
        assert_eq!(b.copy_w, 8);
        assert_eq!(b.copy_h, 8);
        assert!(b.x0 + b.copy_w <= 160);
        assert!(b.y0 + b.copy_h <= 90);

        // Origin (0, 0) on tiny 1x1 image
        let tiny = compute_patch_bounds(0, 0, 5, 1, 1);
        assert_eq!((tiny.x0, tiny.y0, tiny.copy_w, tiny.copy_h), (0, 0, 1, 1));
    }

    #[test]
    fn validate_plane_layout_rejects_zero_misaligned_and_truncated_planes() {
        // Valid 16-bit plane with padded stride
        assert_eq!(
            validate_plane_layout(0, 100, 50, 256, 2, 256 * 50).unwrap(),
            (128, 12800)
        );
        // Zero dims rejected
        assert!(validate_plane_layout(0, 0, 50, 256, 2, 256 * 50).is_err());
        assert!(validate_plane_layout(0, 100, 0, 256, 2, 256 * 50).is_err());
        // Stride smaller than width * bps rejected
        assert!(validate_plane_layout(0, 100, 50, 198, 2, 198 * 50).is_err());
        // Stride not divisible by bps rejected
        assert!(validate_plane_layout(0, 100, 50, 201, 2, 201 * 50).is_err());
        // Truncated slice rejected
        assert!(validate_plane_layout(0, 100, 50, 200, 2, 200 * 50 - 1).is_err());
    }
}
