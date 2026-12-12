using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BotLib.Extensions;
using BotLib.Wpf.Extensions;

namespace BotLib.Misc
{
    public class DelayCaller
    {
        private static ConcurrentDictionary<DelayCaller, bool> _set = new ConcurrentDictionary<DelayCaller, bool>();
        private Action _act;
        private object _synobj = new object();
        private bool _isBusy = false;
        private int _delayMs;
        private DateTime _callTime = DateTime.MaxValue;
        private Timer _timer;
        private long _scheduleVersion;
        public static void CallAfterDelayInUIThread(Action act, int delayMs)
        {
            CallAfterDelay(act, delayMs, true);
        }

        public static void CallAfterDelay(Action act, int delayMs, bool runInUiThread)
        {
            if (delayMs > 0)
            {
                DelayCaller dc = null;
                dc = new DelayCaller(()=>
                {
                    try
                    {
                        act();
                    }
                    finally
                    {
                        _set.xTryRemove(dc);
                    }
                }, delayMs, runInUiThread);
                _set.TryAdd(dc, true);
                dc.CallAfterDelay();
            }
            else if (runInUiThread)
            {
                DispatcherEx.xInvoke(act);
            }
            else
            {
                act();
            }
        }

        public DelayCaller(Action act, int delayMs, bool useUIThread)
        {
           _act = (useUIThread ? new Action(()=>
            {
                DispatcherEx.xInvoke(act);
            }) : act);
           _delayMs = delayMs;
        }

        public void CallAfterDelay()
        {
            lock (_synobj)
            {
                _callTime = DateTime.Now;
                // Debounced calls can reschedule within the same clock tick.
                ++_scheduleVersion;
                if (_timer == null)
                {
                    int dut =_delayMs / 3;
                    if (dut <= 0)
                    {
                        dut = 1;
                    }
                   _timer = new Timer(new TimerCallback(this.Callback), null, dut, dut);
                }
            }
        }

        private void Callback(object state)
        {
            long scheduleVersion;
            lock (_synobj)
            {
                if (this._isBusy || !this._callTime.xIsTimeElapseMoreThanMs(this._delayMs))
                {
                    return;
                }
                scheduleVersion = _scheduleVersion;
                _isBusy = true;
            }
            try
            {
                _act();
            }
            catch (Exception ex)
            {
                Log.Exception(ex);
            }
            finally
            {
                lock (_synobj)
                {
                    if (scheduleVersion == _scheduleVersion)
                    {
                        _callTime = DateTime.MaxValue;
                        _timer.Dispose();
                        _timer = null;
                    }
                    _isBusy = false;
                }
            }
        }
    }
}
