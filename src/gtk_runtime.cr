lib LibGC
  fun set_finalize_on_demand = GC_set_finalize_on_demand(value : LibC::Int) : Void
end

# GTK wrappers must be released on the GTK thread, outside widget operations.
# Keep collection automatic; only drain finalizers from the main event loop.
LibGC.set_finalize_on_demand(1)
GLib.timeout(100.milliseconds) do
  LibGC.invoke_finalizers
  true
end

module ArchiveInstaller::GtkRuntime
  def self.run(application : Gio::Application, args : Array(String) = [] of String) : Int32
    # The generated Application#run moves the loop to an isolated thread.
    # GTK must stay on the original thread that initialized the toolkit.
    argv = [PROGRAM_NAME] + args
    c_argv = argv.map(&.to_unsafe)
    LibGio.g_application_run(application, argv.size, c_argv.to_unsafe)
  end
end
