import React, {useState} from 'react';

const views = [
  {
    label: 'Pulse',
    src: '/images/insights-pulse.webp',
    alt: 'Example weekly activity showing 312h 26m of build time saved, 88h 7m of actual build time and 78% estimated savings.',
  },
  {
    label: 'Builds',
    src: '/images/insights-builds.webp',
    alt: 'Recent runs by branch, environment and contributor, with a production run expanded to show both builds.',
  },
];

export default function InsightsPreview() {
  const [view, setView] = useState(views[0]);

  return (
    <div className="tb-insights-preview">
      <div className="tb-insights-controls" role="group" aria-label="Insights screenshots">
        {views.map(item => (
          <button
            key={item.label}
            type="button"
            aria-pressed={item === view}
            onClick={() => setView(item)}>
            {item.label}
          </button>
        ))}
      </div>
      <a href={view.src} target="_blank" rel="noreferrer">
        <img src={view.src} alt={view.alt} width="2920" height="1880" loading="lazy" />
        <span>Sample data · View {view.label} full size</span>
      </a>
    </div>
  );
}
